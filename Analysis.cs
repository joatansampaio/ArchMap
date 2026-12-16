namespace ArchMap;

/// A folder looked at as one module: how much code it holds behind how small an interface.
public class UnitResult {
	public string Path { get; init; } = "";
	public int Id { get; init; }
	public int Lines { get; set; }
	public int Types { get; set; }
	/// Types other code outside the unit uses.
	public int ExposedTypes { get; set; }
	/// What outside code uses: one entry per member of a service, one per data type.
	public int Interface { get; set; }
	/// Lines ÷ Interface. High is deep, low is shallow.
	public int? Depth { get; set; }
	/// Modules outside it that use it, and modules it uses.
	public List<CountedPath> UsedBy { get; set; } = new();
	public List<CountedPath> Uses { get; set; } = new();
	/// Modules it uses that also use it: a cycle of two.
	public List<string> TwoWay { get; set; } = new();
	public List<string> TablesWritten { get; set; } = new();
	public string Class { get; set; } = "";
	public string Why { get; set; } = "";
	/// The interface entries most outside modules use, with one place each is used.
	public List<InterfaceEntry> TopInterface { get; set; } = new();
}

public record CountedPath(string Path, int Links);
public record MethodGroup(List<string> Methods, int Lines, Evidence At);

public record InterfaceEntry(string Name, string Kind, int Users, Evidence At);

/// One class with the standard object-oriented measures.
public class ClassResult {
	public string Path { get; init; } = "";
	public int Id { get; init; }
	public string Name { get; init; } = "";
	public string Kind { get; init; } = "";
	public string? File { get; init; }
	public int Lines { get; init; }
	public int Methods { get; init; }
	public int State { get; init; }
	public int Wmc { get; init; }
	public int? Lcom4 { get; init; }
	/// The method groups behind LCOM4, biggest first: names, total lines and where the first one is.
	public List<MethodGroup> Groups { get; init; } = new();
	/// Other types of this repo it uses (efferent coupling).
	public int Uses { get; init; }
	/// Other types of this repo that use it (afferent coupling).
	public int UsedBy { get; init; }
	public int Inheritance { get; init; }
	public int Children { get; init; }
	public int MaxComplexity { get; init; }
	public string? MostComplex { get; init; }
	public Evidence? MostComplexAt { get; init; }
	public int MaxParameters { get; init; }
	public bool Static { get; init; }
	public bool Data { get; init; }
	public string Class { get; set; } = "ok";
	public List<string> Flags { get; set; } = new();
}

public class AnalysisResult {
	public List<string> Scope { get; set; } = new();
	public string Commit { get; set; } = "";
	public List<UnitResult> Units { get; set; } = new();
	public List<ClassResult> Classes { get; set; } = new();
	public List<RuleResult> Rules { get; set; } = new();
	public List<string> AiRules { get; set; } = new();
	public List<string> Errors { get; set; } = new();
}

/// Measures any part of the code the user picks, from a whole project down to one class,
/// and checks the rules written for it. Everything here is static and repeatable.
public class Analyzer {
	public static readonly HashSet<string> CouplingKinds = ["ref", "message", "actor"];

	// Thresholds, one place. Units: lines per interface entry. Classes: the usual limits.
	public const int DeepAt = 100;
	public const int ShallowBelow = 40;

	/// Test setup that lives in the code and touches every module on purpose; not a real user.
	public static string[] TestSupport => Profile.Current.TestSupport;
	public const int GodWmc = 50;
	public const int GodLines = 300;
	public const int LowCohesion = 3;
	public const int ComplexMethod = 15;
	public const int LongParameters = 7;
	public const int HelperBagMethods = 10;
	public const int DeepInheritance = 4;

	readonly Graph _graph;
	readonly CSharpScan _cs;
	readonly string _commit;
	readonly Dictionary<Node, List<Node>> _children;
	readonly Dictionary<Node, List<MemberUse>> _usesOf;
	readonly Dictionary<string, int> _subclasses;
	readonly List<Edge> _coupling;

	public Analyzer(Graph graph, CSharpScan cs, string commit) {
		_graph = graph;
		_cs = cs;
		_commit = commit;
		_children = graph.Nodes.Where(n => n.Parent >= 0).GroupBy(n => graph.Nodes[n.Parent]).ToDictionary(g => g.Key, g => g.ToList());
		_usesOf = cs.MemberUses.GroupBy(u => u.Target).ToDictionary(g => g.Key, g => g.ToList());
		_subclasses = cs.Classes.Values.Where(c => c.BaseType != null).GroupBy(c => c.BaseType!).ToDictionary(g => g.Key, g => g.Count());
		_coupling = graph.Edges.Where(e => CouplingKinds.Contains(e.Kind)).ToList();
	}

	public static bool Inside(string path, string scope) => path == scope || path.StartsWith(scope + "/", StringComparison.Ordinal);

	static bool IsCode(Node n) => Profile.Current.IsCode(n.Path) && n.Kind != "group";

	/// Code whose use of a module counts: production code, not test setup.
	static bool IsUser(Node n) => IsCode(n) && !TestSupport.Any(t => Inside(n.Path, t));

	public AnalysisResult Run(IEnumerable<string> scopes, RuleSet? rules) {
		var result = new AnalysisResult { Commit = _commit, Scope = scopes.Distinct().ToList() };
		var unitNodes = new List<Node>();
		var classNodes = new HashSet<Node>();
		foreach (var path in result.Scope) {
			var node = _graph.Find(path);
			if (node == null) {
				result.Errors.Add($"Nothing called {path} is on the map.");
				continue;
			}
			if (node.Kind == "group") {
				// The scope itself and each folder inside it. A whole project is too coarse to be a module.
				if (path.Contains('/')) {
					unitNodes.Add(node);
				}
				unitNodes.AddRange((_children.GetValueOrDefault(node) ?? []).Where(c => c.Kind == "group" && Leaves(c).Any(IsCode)));
			}
			classNodes.UnionWith(Leaves(node).Where(n => _cs.Classes.ContainsKey(n)));
		}
		result.Units = unitNodes.Distinct().Select(Unit).OrderBy(u => u.Depth ?? int.MaxValue).ToList();
		result.Classes = classNodes.Select(ClassOf).OrderBy(c => ClassRank(c.Class)).ThenByDescending(c => c.Wmc).ToList();
		if (rules != null) {
			result.Errors.AddRange(rules.Errors);
			result.Rules = rules.Rules.Select(r => r.Check(this, result)).ToList();
			result.AiRules = rules.AiRules;
		}
		return result;
	}

	public IEnumerable<Node> Leaves(Node node) {
		if (node.Kind != "group") {
			yield return node;
			yield break;
		}
		foreach (var child in _children.GetValueOrDefault(node) ?? []) {
			foreach (var leaf in Leaves(child)) {
				yield return leaf;
			}
		}
	}

	/// The module a node outside `unit` belongs to, at the level just below where the two paths part.
	public static string NeighbourOf(string path, string unit) {
		var a = path.Split('/');
		var b = unit.Split('/');
		var common = 0;
		while (common < a.Length && common < b.Length && a[common] == b[common]) {
			common++;
		}
		return string.Join('/', a.Take(Math.Min(a.Length, Math.Max(common + 1, 2))));
	}

	UnitResult Unit(Node unit) {
		var types = Leaves(unit).Where(IsCode).ToList();
		var inside = types.ToHashSet();
		var outsideUses = types.SelectMany(t => _usesOf.GetValueOrDefault(t) ?? [])
			.Where(u => !inside.Contains(u.From) && IsUser(u.From))
			.ToList();

		// The interface: members of services, and data types as one entry each.
		var entries = new Dictionary<string, (string Kind, HashSet<string> Users, Evidence At, Node Target)>(StringComparer.Ordinal);
		var membersUsed = outsideUses.Where(u => u.Member != "").Select(u => u.Target).ToHashSet();
		foreach (var use in outsideUses) {
			var facts = _cs.Classes.GetValueOrDefault(use.Target);
			var data = facts == null || facts.IsData || facts.Enum;
			string name;
			string kind;
			if (data) {
				(name, kind) = (use.Target.Name, facts?.Enum == true ? "enum" : "data type");
			} else if (use.Member == ".state") {
				(name, kind) = ($"{use.Target.Name} (state)", "state");
			} else if (use.Member != "") {
				(name, kind) = ($"{use.Target.Name}.{(use.Member == ".ctor" ? "new" : use.Member)}", "member");
			} else if (!membersUsed.Contains(use.Target)) {
				(name, kind) = (use.Target.Name, "type");
			} else {
				continue;
			}
			if (!entries.TryGetValue(name, out var entry)) {
				entry = (kind, new HashSet<string>(StringComparer.Ordinal), use.At, use.Target);
				entries[name] = entry;
			}
			entry.Users.Add(NeighbourOf(use.From.Path, unit.Path));
		}

		var lines = types.Sum(t => t.Loc);
		var usedBy = outsideUses.GroupBy(u => NeighbourOf(u.From.Path, unit.Path))
			.Select(g => new CountedPath(g.Key, g.Count())).OrderByDescending(c => c.Links).ToList();
		var uses = _coupling.Where(e => inside.Contains(_graph.Nodes[e.Source]) && !inside.Contains(_graph.Nodes[e.Target]) && IsCode(_graph.Nodes[e.Target]))
			.GroupBy(e => NeighbourOf(_graph.Nodes[e.Target].Path, unit.Path))
			.Select(g => new CountedPath(g.Key, g.Count())).OrderByDescending(c => c.Links).ToList();
		var result = new UnitResult {
			Path = unit.Path,
			Id = unit.Id,
			Lines = lines,
			Types = types.Count,
			ExposedTypes = outsideUses.Select(u => u.Target).Distinct().Count(),
			Interface = entries.Count,
			Depth = entries.Count > 0 ? lines / entries.Count : null,
			UsedBy = usedBy,
			Uses = uses,
			TwoWay = uses.Select(u => u.Path).Intersect(usedBy.Select(u => u.Path)).Order(StringComparer.Ordinal).ToList(),
			TablesWritten = _graph.Edges.Where(e => e.Kind == "db-write" && inside.Contains(_graph.Nodes[e.Source]))
				.Select(e => _graph.Nodes[e.Target].Name).Distinct().Order(StringComparer.Ordinal).ToList(),
			TopInterface = entries.OrderByDescending(e => e.Value.Users.Count).ThenBy(e => e.Key, StringComparer.Ordinal).Take(15)
				.Select(e => new InterfaceEntry(e.Key, e.Value.Kind, e.Value.Users.Count, e.Value.At)).ToList(),
		};
		// Reusable building blocks: static helpers, abstract or generic base classes.
		var reusable = entries.Values.Count(e => _cs.Classes.GetValueOrDefault(e.Target) is { } f && (f.Static || f.Abstract || e.Target.Name.Contains('<')));
		var dataOnly = types.All(t => _cs.Classes.GetValueOrDefault(t) is not { } f || f.IsData || f.Enum);
		// Ports and contracts: mostly interfaces, with the records they pass and a class for every ten at most.
		// Their depth is in the implementations.
		var interfaces = types.Count(t => t.Kind == "interface");
		var services = types.Count(t => t.Kind != "interface" && t.Kind != "record" && _cs.Classes.GetValueOrDefault(t) is { } f && !f.IsData && !f.Enum);
		var contracts = !dataOnly && interfaces >= 0.4 * types.Count && services * 10 <= interfaces;
		Classify(result, entries.Count > 0 ? (double)reusable / entries.Count : 0, dataOnly, contracts);
		return result;
	}

	void Classify(UnitResult u, double reusableShare, bool dataOnly, bool contracts) {
		if (u.Interface == 0) {
			u.Class = "closed";
			u.Why = "Nothing outside it uses it directly; it is reached only through messages, routes or registration.";
			return;
		}
		if (dataOnly) {
			u.Class = "data";
			u.Why = "Only records, DTOs and enums: a folder of shapes other code passes around. Depth does not apply.";
			return;
		}
		if (contracts) {
			u.Class = "contracts";
			u.Why = "Only interfaces and the data types they pass: ports that other code implements. Depth does not apply; judge the implementations.";
			return;
		}
		var serviceShare = (double)u.TopInterface.Count(e => e.Kind == "member") / Math.Max(1, u.TopInterface.Count);
		// A toolkit is reusable code that owns no data. A module that owns tables and still exposes this much is leaky.
		var toolkit = reusableShare >= 0.5 && u.TablesWritten.Count == 0;
		if (u.Depth >= DeepAt) {
			u.Class = "deep";
			u.Why = $"{u.Lines:N0} lines behind {u.Interface} entry points ({u.Depth} lines each): callers need to know little to use a lot.";
		} else if (u.Depth < ShallowBelow && toolkit) {
			u.Class = "toolkit";
			u.Why = $"{u.Interface} entry points for {u.Lines:N0} lines, but {Math.Round(reusableShare * 100)}% of what outsiders use are static helpers or abstract and generic base classes: a toolkit, shallow by design.";
		} else if (u.Depth < ShallowBelow) {
			u.Class = "shallow";
			u.Why = $"Outside code uses {u.Interface} of its members and types for only {u.Lines:N0} lines ({u.Depth} lines each), "
				+ $"and {u.ExposedTypes} of its {u.Types} types. Its internals are its users' business{(serviceShare > 0.5 ? ", mostly through service members, not data" : "")}.";
		} else {
			u.Class = "medium";
			u.Why = $"{u.Depth} lines per entry point: between deep ({DeepAt}+) and shallow (under {ShallowBelow}).";
		}
	}

	ClassResult ClassOf(Node node) {
		var f = _cs.Classes[node];
		var outgoing = _coupling.Where(e => e.Source == node.Id && e.Kind == "ref").Select(e => e.Target).Distinct().Count();
		var incoming = (_usesOf.GetValueOrDefault(node) ?? []).Select(u => u.From).Distinct().Count();
		var complex = f.Methods.OrderByDescending(m => m.Complexity).FirstOrDefault();
		var c = new ClassResult {
			Path = node.Path,
			Id = node.Id,
			Name = node.Name,
			Kind = node.Kind,
			File = node.File,
			Lines = node.Loc,
			Methods = f.Methods.Count,
			State = f.Fields + f.Properties,
			Wmc = f.Wmc,
			Lcom4 = f.Lcom4,
			Groups = (f.MethodGroups ?? []).Select(g => new MethodGroup(g.Select(m => m.Name).Distinct().ToList(), g.Sum(m => m.Lines), g.OrderByDescending(m => m.Lines).First().At))
				.OrderByDescending(g => g.Lines).ToList(),
			Uses = outgoing,
			UsedBy = incoming,
			Inheritance = f.Inheritance,
			Children = _subclasses.GetValueOrDefault(f.FullName),
			MaxComplexity = f.MaxComplexity,
			MostComplex = complex?.Name,
			MostComplexAt = complex?.At,
			MaxParameters = f.MaxParameters,
			Static = f.Static,
			Data = f.IsData,
		};
		var userModules = (_usesOf.GetValueOrDefault(node) ?? []).Select(u => NeighbourOf(u.From.Path, node.Path.Contains('/') ? node.Path[..node.Path.LastIndexOf('/')] : node.Path)).Distinct().Count();
		if (c.Wmc >= GodWmc && c.Lines >= GodLines && (c.Lcom4 >= LowCohesion || c.Uses >= 20)) {
			c.Flags.Add($"god class: complexity {c.Wmc}, {c.Lines} lines, {(c.Lcom4 >= LowCohesion ? $"{c.Lcom4} unrelated groups of methods" : $"uses {c.Uses} types")}");
		}
		if (c.Lcom4 >= LowCohesion && f.Methods.Count(m => !m.Static) >= 6) {
			c.Flags.Add($"low cohesion: its methods fall into {c.Lcom4} groups that share no state");
		}
		if (f.Static && f.Methods.Count >= HelperBagMethods && userModules >= 3) {
			c.Flags.Add($"helper bag: static, {f.Methods.Count} methods, used from {userModules} places");
		}
		if (c.MaxComplexity >= ComplexMethod) {
			c.Flags.Add($"complex method: {c.MostComplex} has complexity {c.MaxComplexity}");
		}
		if (c.MaxParameters >= LongParameters) {
			c.Flags.Add($"long parameter list: {c.MaxParameters} parameters");
		}
		if (c.Inheritance >= DeepInheritance) {
			c.Flags.Add($"deep inheritance: {c.Inheritance} base classes");
		}
		c.Class = c.Flags.Count > 0 ? c.Flags[0].Split(':')[0] : c.Data ? "data" : "ok";
		return c;
	}

	static int ClassRank(string c) => c switch {
		"god class" => 0,
		"low cohesion" => 1,
		"helper bag" => 2,
		"complex method" => 3,
		"long parameter list" => 4,
		"deep inheritance" => 5,
		"ok" => 6,
		_ => 7,
	};

	// ---- what rules need ---------------------------------------------------

	public Graph Graph => _graph;
	public string Commit => _commit;
	public CSharpScan Scan => _cs;
	public IEnumerable<Edge> Coupling => _coupling;
	public List<MemberUse> UsesOf(Node n) => _usesOf.GetValueOrDefault(n) ?? [];
	public static bool IsCodeNode(Node n) => IsUser(n);
}
