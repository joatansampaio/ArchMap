namespace ArchMap;

using Microsoft.CodeAnalysis;

/// One AI-contracted module: a class marked [AiContractedModule] whose namespace is split into a
/// Contract that people own and an AiImpl that agents may change. The checks below are the same as
/// the tmly-analyzers project's AiContractAnalyzer (TMLY001-004), so the map shows what the build
/// rejects. Attributes are matched by class name, in any namespace.
public class ContractModule {
	public Node Declaration { get; init; } = null!;
	/// The project the module is in. Layout, reach and surface are checked only there, as the analyzer
	/// checks only the assembly that declares the module.
	public string Prefix { get; init; } = "";
	public string Namespace { get; init; } = "";
	public string ContractNamespace => Namespace + ".Contract";
	public string AiImplNamespace => Namespace + ".AiImpl";
	/// Outside namespaces AiImpl may use. A namespace matches exactly: System does not let in System.IO.
	public HashSet<string> Namespaces { get; } = new(StringComparer.Ordinal);
	/// Full names of outside types AiImpl may use.
	public HashSet<string> MayUse { get; } = new(StringComparer.Ordinal);
	/// Full names of outside types that may use AiImpl.
	public HashSet<string> MayBeUsedBy { get; } = new(StringComparer.Ordinal);

	public string Zone(string ns) =>
		ns == Namespace ? "root"
		: Within(ns, ContractNamespace) ? "contract"
		: Within(ns, AiImplNamespace) ? "aiimpl"
		: ns.StartsWith(Namespace + ".", StringComparison.Ordinal) ? "stray"
		: "outside";

	static bool Within(string ns, string container) => ns == container || ns.StartsWith(container + ".", StringComparison.Ordinal);

	/// The module a class declares, if it carries [AiContractedModule].
	public static ContractModule? Read(INamedTypeSymbol type, Node node, string prefix, Func<INamedTypeSymbol, string> fullName) {
		var attributes = type.GetAttributes();
		if (!attributes.Any(a => a.AttributeClass?.Name == "AiContractedModuleAttribute")) {
			return null;
		}
		var module = new ContractModule {
			Declaration = node,
			Prefix = prefix,
			Namespace = type.ContainingNamespace is { IsGlobalNamespace: false } home ? home.ToDisplayString() : "",
		};
		foreach (var a in attributes) {
			var name = a.AttributeClass?.Name;
			if (name is not ("AiImplMayUseAttribute" or "AiImplMayBeUsedByAttribute") || a.ConstructorArguments.Length == 0) {
				continue;
			}
			switch (a.ConstructorArguments[0].Value) {
				case INamedTypeSymbol listed:
					(name == "AiImplMayUseAttribute" ? module.MayUse : module.MayBeUsedBy).Add(fullName(listed.OriginalDefinition));
					break;
				case string ns when name == "AiImplMayUseAttribute":
					module.Namespaces.Add(ns);
					break;
			}
		}
		return module;
	}
}

/// A use the contract forbids, drawn on the map as a rule line.
public record ContractBreak(int From, int To, string Rule);

public static class AiContract {
	public const string Kind = "ai-contract";

	/// Marks each module's bubbles and finds every break. Runs at the end of a scan.
	public static List<Problem> Check(CSharpScan cs, Graph g) {
		var problems = new List<Problem>();
		foreach (var m in cs.ContractModules) {
			MarkZones(m, g);
			problems.AddRange(Check(m, cs, g));
		}
		g.Breaks.AddRange(problems.SelectMany(p => p.Places)
			.Where(p => p.FromId != null && p.ToId != null && p.FromId != p.ToId)
			.Select(p => new ContractBreak(p.FromId!.Value, p.ToId!.Value, p.Who ?? ""))
			.Distinct());
		return problems;
	}

	static void MarkZones(ContractModule m, Graph g) {
		if (m.Declaration.Parent < 0) {
			return;
		}
		var module = g.Nodes[m.Declaration.Parent];
		module.Zone = "module";
		if (g.Find(module.Path + "/Contract") is { } contract) {
			contract.Zone = "contract";
		}
		if (g.Find(module.Path + "/AiImpl") is { } ai) {
			ai.Zone = "aiimpl";
		}
	}

	static string Ns(Node n) => n.Detail ?? "";

	static string FullName(Node n) => Ns(n) is { Length: > 0 } ns ? $"{ns}.{n.Name.Split('<')[0]}" : n.Name.Split('<')[0];

	static string NamespaceOf(string fullName) => fullName.LastIndexOf('.') is var i and > 0 ? fullName[..i] : "";

	static string Short(string fullName) => fullName[(fullName.LastIndexOf('.') + 1)..];

	static string Where(Evidence? at) => at == null ? "" : $" at {at.File}:{at.Line}";

	static bool IsType(Node n) => n.Kind != "group" && n.Detail != null && Profile.Current.IsCode(n.Path);

	static IEnumerable<Problem> Check(ContractModule m, CSharpScan cs, Graph g) {
		bool Own(Node n) => n.Path.StartsWith(m.Prefix + "/", StringComparison.Ordinal);
		var types = g.Nodes.Where(IsType).ToList();
		var refs = g.Edges.Where(e => e.Kind == "ref").Select(e => (Edge: e, From: g.Nodes[e.Source], To: g.Nodes[e.Target])).ToList();
		var module = m.Declaration.Parent >= 0 ? g.Nodes[m.Declaration.Parent] : m.Declaration;
		var name = m.Declaration.Name;

		// TMLY001: every type of the module is in its Contract or its AiImpl.
		var stray = types.Where(t => Own(t) && t != m.Declaration && m.Zone(Ns(t)) is "root" or "stray").ToList();
		if (stray.Count > 0) {
			yield return new Problem {
				Id = $"{Kind}:{m.Namespace}:layout",
				Kind = Kind,
				Severity = "high",
				Title = $"{stray.Count} {(stray.Count == 1 ? "type is" : "types are")} in {m.Namespace} outside Contract and AiImpl",
				Why = $"{m.Namespace} is AI-contracted ({name}): its types belong in {m.ContractNamespace} or {m.AiImplNamespace}, so each one is clearly owned by people or by agents. The build fails with TMLY001.",
				Fix = $"Move each type into {m.ContractNamespace} if people own it, or {m.AiImplNamespace} if agents may change it.",
				Places = stray.Select(t => new Place {
					Text = $"{t.Name} is in {Ns(t)}{(t.File != null ? $", in {t.File}" : "")}",
					Who = "TMLY001",
					Note = $"in {Ns(t)}",
					ToId = t.Id,
				}).ToList(),
				Nodes = [module.Id],
			};
		}

		// What AiImpl may use: the module itself, the allowed namespaces and types, and any outside
		// type the contract's own surface shows.
		var surfaceOutside = cs.Exposures.Where(x => Own(x.From) && m.Zone(Ns(x.From)) == "contract" && m.Zone(NamespaceOf(x.Type)) == "outside")
			.Select(x => x.Type).ToHashSet(StringComparer.Ordinal);
		bool Allowed(string fullName) {
			var ns = NamespaceOf(fullName);
			return m.Zone(ns) != "outside" || m.Namespaces.Contains(ns) || m.MayUse.Contains(fullName) || surfaceOutside.Contains(fullName);
		}

		// TMLY002: AiImpl uses only what the contract allows.
		var reach = refs.Where(r => Own(r.From) && IsType(r.From) && m.Zone(Ns(r.From)) == "aiimpl" && IsType(r.To) && !Allowed(FullName(r.To)))
			.Select(r => (r.From, Type: FullName(r.To), To: (Node?)r.To, At: r.Edge.Samples.FirstOrDefault()))
			.Concat(cs.OutsideUses.Where(u => Own(u.From) && m.Zone(Ns(u.From)) == "aiimpl" && !Allowed(u.Type))
				.Select(u => (u.From, u.Type, To: (Node?)null, At: (Evidence?)u.At)))
			.OrderBy(x => x.Type, StringComparer.Ordinal).ThenBy(x => x.From.Name, StringComparer.Ordinal)
			.ToList();
		if (reach.Count > 0) {
			var used = reach.Select(x => x.Type).Distinct().ToList();
			yield return new Problem {
				Id = $"{Kind}:{m.Namespace}:reach",
				Kind = Kind,
				Severity = "high",
				Title = $"AiImpl in {m.Namespace} uses {used.Count} {(used.Count == 1 ? "type" : "types")} outside its contract: {string.Join(", ", used.Take(4).Select(Short))}{(used.Count > 4 ? ", …" : "")}",
				Why = $"AI-owned code may use only its module, Contract, and what {name} allows, so agents cannot tie it to the rest of the code. The build fails with TMLY002.",
				Fix = $"Reach it through {m.ContractNamespace}, or, if people agree, allow it in {name} with [AiImplMayUse]: that is a contract change.",
				Places = reach.Select(x => new Place {
					Text = $"{x.From.Name} uses {x.Type}{Where(x.At)}",
					Who = "TMLY002",
					Note = $"uses {Short(x.Type)}",
					At = x.At,
					FromId = x.From.Id,
					ToId = x.To?.Id,
				}).ToList(),
				Nodes = [module.Id, .. reach.Where(x => x.To != null).Select(x => x.To!.Id).Distinct()],
			};
		}

		// TMLY003: nothing outside the module uses AiImpl.
		var inward = refs.Where(r => IsType(r.From) && m.Zone(Ns(r.From)) == "outside" && IsType(r.To) && m.Zone(Ns(r.To)) == "aiimpl" && !m.MayBeUsedBy.Contains(FullName(r.From)))
			.OrderBy(r => r.From.Path, StringComparer.Ordinal).ToList();
		if (inward.Count > 0) {
			var users = inward.Select(r => r.From).Distinct().ToList();
			yield return new Problem {
				Id = $"{Kind}:{m.Namespace}:outside-use",
				Kind = Kind,
				Severity = "high",
				Title = $"{users.Count} {(users.Count == 1 ? "class" : "classes")} outside {m.Namespace} {(users.Count == 1 ? "uses" : "use")} its AiImpl",
				Why = $"Only {m.ContractNamespace} and {m.AiImplNamespace} may use AI-owned code, so agents can change it without breaking the rest. The build fails with TMLY003.",
				Fix = $"Use what {m.ContractNamespace} offers instead, or add it to the contract. Only if people agree, allow the class in {name} with [AiImplMayBeUsedBy].",
				Places = inward.Select(r => new Place {
					Text = $"{r.From.Name} uses {r.To.Name}{Where(r.Edge.Samples.FirstOrDefault())}",
					Who = "TMLY003",
					Note = $"uses {r.To.Name}",
					At = r.Edge.Samples.FirstOrDefault(),
					FromId = r.From.Id,
					ToId = r.To.Id,
				}).ToList(),
				Nodes = [module.Id, .. users.Select(u => u.Id)],
			};
		}

		// TMLY004: no AiImpl type shows in the contract's surface.
		var exposed = cs.Exposures.Where(x => Own(x.From) && m.Zone(Ns(x.From)) == "contract" && m.Zone(NamespaceOf(x.Type)) == "aiimpl")
			.OrderBy(x => x.From.Name, StringComparer.Ordinal).ThenBy(x => x.Member, StringComparer.Ordinal).ToList();
		if (exposed.Count > 0) {
			var shown = exposed.Select(x => Short(x.Type)).Distinct().ToList();
			yield return new Problem {
				Id = $"{Kind}:{m.Namespace}:exposure",
				Kind = Kind,
				Severity = "high",
				Title = $"Contract in {m.Namespace} exposes {shown.Count} AiImpl {(shown.Count == 1 ? "type" : "types")}: {string.Join(", ", shown.Take(4))}{(shown.Count > 4 ? ", …" : "")}",
				Why = $"Contract code may use AiImpl inside its methods, but an AiImpl type in a public or protected signature, a base type or a serialized property makes AI-owned code part of the contract. The build fails with TMLY004.",
				Fix = "Show a Contract type there instead, and convert to and from the AiImpl type inside the method.",
				Places = exposed.Select(x => new Place {
					Text = $"{x.Member} shows {Short(x.Type)}{Where(x.At)}",
					Who = "TMLY004",
					Note = $"shows {Short(x.Type)}",
					At = x.At,
					FromId = x.From.Id,
					ToId = x.Target?.Id,
				}).ToList(),
				Nodes = [module.Id],
			};
		}
	}
}
