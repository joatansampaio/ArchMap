namespace ArchMap;

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

/// Coupling numbers for one module (core/X or api/X), from type references, messages and actor sends.
public class ModuleMetrics {
	public string Module { get; init; } = "";
	public int Lines { get; set; }
	public int Types { get; set; }
	public int AbstractTypes { get; set; }
	/// Modules that use this one (afferent coupling).
	public int UsedBy { get; set; }
	/// Modules this one uses (efferent coupling).
	public int Uses { get; set; }
	/// Uses / (Uses + UsedBy): 0 = everything leans on it and it leans on nothing, 1 = the reverse.
	public double Instability { get; set; }
	/// Share of its types that are interfaces or abstract classes.
	public double Abstractness { get; set; }
	/// |Abstractness + Instability - 1|: near 0 is balanced; near 1 is either rigid and heavily used, or abstract and unused.
	public double Distance { get; set; }
	public int CycleSize { get; set; }
	public List<string> TablesWritten { get; set; } = new();
	/// Its types that any other code module (core or api) uses directly.
	public int Exposed { get; set; }
	/// Its types that other core modules use directly: the interface the rest of the domain sees.
	public int ExposedToCore { get; set; }
	/// Core modules that use at least one of its types.
	public int CoreUsers { get; set; }
	/// Lines ÷ ExposedToCore, John Ousterhout's "deep module" idea: much code behind a small interface is deep, the reverse shallow.
	public int? Depth { get; set; }
}

/// One thing that may be wrong, with enough evidence for an agent to judge it by reading the code.
public class Candidate {
	public string Id { get; init; } = "";
	public string Category { get; init; } = "";
	public int Score { get; set; }
	public string Title { get; init; } = "";
	public string Why { get; init; } = "";
	public List<string> Evidence { get; init; } = new();
	public List<string> FixShapes { get; init; } = new();
	public List<string> Verify { get; init; } = new();
	public List<string> Nodes { get; init; } = new();
}

/// Writes arch-report.md and arch-report.json: module coupling numbers and a ranked
/// list of candidate gaps, each with file:line evidence, typical fixes and what to check.
public class Report {
	static readonly HashSet<string> CouplingKinds = ["ref", "message", "actor"];

	readonly Graph _graph;
	readonly Dictionary<int, Node> _moduleOf = new();
	readonly Dictionary<(Node From, Node To), List<Edge>> _pairs = new();

	public Dictionary<Node, ModuleMetrics> Modules { get; } = new();
	public List<Candidate> Candidates { get; } = new();

	public Report(Graph graph) {
		_graph = graph;
	}

	Node ModuleOf(Node node) {
		if (_moduleOf.TryGetValue(node.Id, out var cached)) {
			return cached;
		}
		var current = node;
		while (current.Parent > 0 && current.Path.Count(c => c == '/') > 1) {
			current = _graph.Nodes[current.Parent];
		}
		_moduleOf[node.Id] = current;
		return current;
	}

	static bool IsCode(Node module) => Profile.Current.IsCode(module.Path);

	public void Run() {
		foreach (var edge in _graph.Edges.Where(e => CouplingKinds.Contains(e.Kind))) {
			var from = ModuleOf(_graph.Nodes[edge.Source]);
			var to = ModuleOf(_graph.Nodes[edge.Target]);
			if (from == to || !IsCode(from) || !IsCode(to)) {
				continue;
			}
			if (!_pairs.TryGetValue((from, to), out var list)) {
				list = new();
				_pairs[(from, to)] = list;
			}
			list.Add(edge);
		}
		ComputeMetrics();

		CycleEdges();
		FoundationOnFeature();
		ZoneOfPain();
		GodTypes();
		SharedTableWrites();
		ApiWritesTables();
		ShallowModules();

		Candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
	}

	void ComputeMetrics() {
		var modules = _graph.Nodes.Where(n => n.Path.Count(c => c == '/') == 1 && IsCode(n)).ToList();
		var cycles = GraphAlgorithms.StronglyConnected(_pairs.Keys.GroupBy(k => k.From).ToDictionary(g => g.Key, g => g.Select(k => k.To).ToList()))
			.Where(c => c.Count > 1)
			.SelectMany(c => c.Select(n => (n, c.Count)))
			.ToDictionary(x => x.n, x => x.Count);
		var leaves = _graph.Nodes.Where(n => n.Kind != "group").GroupBy(ModuleOf).ToDictionary(g => g.Key, g => g.ToList());
		var writes = _graph.Edges.Where(e => e.Kind == "db-write")
			.GroupBy(e => ModuleOf(_graph.Nodes[e.Source]))
			.ToDictionary(g => g.Key, g => g.Select(e => _graph.Nodes[e.Target].Name).Distinct().Order(StringComparer.Ordinal).ToList());

		var exposed = ExposedTypes(coreOnly: false).ToDictionary(x => x.Key, x => x.Value.Count);
		var exposedToCore = ExposedTypes(coreOnly: true);

		foreach (var module in modules) {
			var types = leaves.GetValueOrDefault(module) ?? new();
			var toCore = exposedToCore.GetValueOrDefault(module);
			var uses = _pairs.Keys.Count(k => k.From == module);
			var usedBy = _pairs.Keys.Count(k => k.To == module);
			var abstractTypes = types.Count(t => t.Abstract);
			var instability = uses + usedBy == 0 ? 0 : (double)uses / (uses + usedBy);
			var abstractness = types.Count == 0 ? 0 : (double)abstractTypes / types.Count;
			Modules[module] = new ModuleMetrics {
				Module = module.Path,
				Lines = types.Sum(t => t.Loc),
				Types = types.Count,
				AbstractTypes = abstractTypes,
				Uses = uses,
				UsedBy = usedBy,
				Instability = Math.Round(instability, 2),
				Abstractness = Math.Round(abstractness, 2),
				Distance = Math.Round(Math.Abs(abstractness + instability - 1), 2),
				CycleSize = cycles.GetValueOrDefault(module),
				TablesWritten = writes.GetValueOrDefault(module) ?? new(),
				Exposed = exposed.GetValueOrDefault(module),
				ExposedToCore = toCore?.Count ?? 0,
				CoreUsers = toCore?.Values.SelectMany(v => v).Distinct().Count() ?? 0,
				Depth = toCore is { Count: > 0 } ? types.Sum(t => t.Loc) / toCore.Count : null,
			};
		}
	}

	/// For each module, its types that other modules use directly, with the modules that use each one.
	Dictionary<Node, Dictionary<Node, HashSet<Node>>> ExposedTypes(bool coreOnly) {
		var result = new Dictionary<Node, Dictionary<Node, HashSet<Node>>>();
		foreach (var ((from, to), edges) in _pairs) {
			if (coreOnly && !Profile.Current.IsMain(from.Path)) {
				continue;
			}
			if (!result.TryGetValue(to, out var types)) {
				types = new();
				result[to] = types;
			}
			foreach (var edge in edges) {
				var type = _graph.Nodes[edge.Target];
				if (!types.TryGetValue(type, out var users)) {
					users = new();
					types[type] = users;
				}
				users.Add(from);
			}
		}
		return result;
	}

	/// Up to six concrete code locations for a set of edges, naming the two types each time.
	IEnumerable<string> EvidenceFor(IEnumerable<Edge> edges, int max = 6) {
		return edges
			.OrderByDescending(e => e.Count)
			.SelectMany(e => e.Samples.Take(2).Select(s => $"`{_graph.Nodes[e.Source].Name}` → `{_graph.Nodes[e.Target].Name}` ({e.Kind}) at `{s}`: `{s.Code}`"))
			.Take(max);
	}

	void Add(Candidate candidate) => Candidates.Add(candidate);

	/// In a cycle, a two-way pair where one direction is much thinner than the other:
	/// the thin direction is usually the misplaced one, and the cheapest to remove.
	void CycleEdges() {
		foreach (var ((from, to), edges) in _pairs) {
			if (!_pairs.TryGetValue((to, from), out var back) || Modules[from].CycleSize == 0) {
				continue;
			}
			var thin = edges.Count;
			var thick = back.Count;
			if (thin > thick || (thin == thick && string.CompareOrdinal(from.Path, to.Path) > 0)) {
				continue;
			}
			var ratio = (double)thin / thick;
			if (ratio > 0.34 || thin > 12) {
				continue;
			}
			var types = edges.Select(e => _graph.Nodes[e.Target].Name).Distinct().Take(6);
			Add(new Candidate {
				Id = $"cycle-edge:{from.Path}->{to.Path}",
				Category = "cycle-edge",
				Score = (int)Math.Clamp(55 + (1 - ratio) * 30 - thin * 2, 20, 90),
				Title = $"{from.Path} → {to.Path} closes a cycle with only {thin} link{(thin == 1 ? "" : "s")} ({thick} the other way)",
				Why = $"{from.Path} and {to.Path} depend on each other. {to.Path} → {from.Path} carries {thick} type-to-type links, the reverse only {thin}, "
					+ $"through {string.Join(", ", types.Select(t => $"`{t}`"))}. The thin direction is usually a type or call that lives in the wrong module.",
				Evidence = EvidenceFor(edges).ToList(),
				FixShapes = [
					$"Move the referenced type(s) into {from.Path}, or down into a module both can use, if they really belong to {from.Path}'s concept.",
					$"Move the code in {from.Path} that needs them over to {to.Path}, if that code is really {to.Path}'s job.",
					$"Invert it: {from.Path} defines an interface or publishes a message, and {to.Path} implements or handles it.",
				],
				Verify = [
					$"Is {to.Path} → {from.Path} (the heavy direction) the intended dependency?",
					"Is the referenced type a plain value or enum that simply sits in the wrong folder (cheap move), or a service with behaviour (needs inverting)?",
					"Are the samples real uses, or only nameof()/doc/test-helper references?",
				],
				Nodes = [from.Path, to.Path],
			});
		}
	}

	/// A module almost everything depends on, depending on a module almost nothing depends on.
	void FoundationOnFeature() {
		var already = Candidates.Where(c => c.Category == "cycle-edge").Select(c => c.Nodes[0] + ">" + c.Nodes[1]).ToHashSet();
		foreach (var ((from, to), edges) in _pairs) {
			var f = Modules[from];
			var t = Modules[to];
			if (f.UsedBy < 20 || t.UsedBy > 6 || already.Contains(from.Path + ">" + to.Path)) {
				continue;
			}
			Add(new Candidate {
				Id = $"foundation-on-feature:{from.Path}->{to.Path}",
				Category = "foundation-on-feature",
				Score = Math.Clamp(70 - edges.Count, 25, 70),
				Title = $"{from.Path} (used by {f.UsedBy} modules) depends on {to.Path} (used by {t.UsedBy})",
				Why = $"A module that {f.UsedBy} others depend on should not depend on a feature module: every change in {to.Path} can now ripple "
					+ $"through {from.Path} to all of its users. {edges.Count} links.",
				Evidence = EvidenceFor(edges).ToList(),
				FixShapes = [
					$"Move the code in {from.Path} that needs {to.Path} into {to.Path}.",
					$"Have {to.Path} plug into {from.Path} through an interface, registration or message instead.",
				],
				Verify = [
					$"Is {to.Path} really a feature, or a foundation module in the wrong folder?",
					"Is the use incidental (one enum, one constant) or structural?",
				],
				Nodes = [from.Path, to.Path],
			});
		}
	}

	/// Heavily used, fully concrete, large modules: every change ripples and nothing can be swapped.
	void ZoneOfPain() {
		var typeFanIn = TypeFanIn();
		foreach (var (module, m) in Modules) {
			if (m.UsedBy < 15 || m.Abstractness >= 0.1 || m.Lines < 2000) {
				continue;
			}
			var hot = typeFanIn.Where(x => ModuleOf(x.Type) == module).OrderByDescending(x => x.Modules).Take(6).ToList();
			Add(new Candidate {
				Id = $"zone-of-pain:{module.Path}",
				Category = "zone-of-pain",
				Score = Math.Clamp(30 + m.UsedBy / 2 + m.Lines / 2000, 30, 75),
				Title = $"{module.Path} is used by {m.UsedBy} modules and is {Math.Round(m.Abstractness * 100)}% abstract ({m.Lines:N0} lines)",
				Why = $"Heavily used concrete code is rigid: every change to it has {m.UsedBy} modules downstream. "
					+ "The types most modules reach into are listed below.",
				Evidence = hot.Select(x => $"`{x.Type.Name}` used by {x.Modules} modules, {x.Type.Loc} lines (`{x.Type.File}`)").ToList(),
				FixShapes = [
					"Split the module by concept, so each user depends on a smaller piece.",
					"Put the most used, most changed services behind interfaces their users depend on.",
					"Move single-user types out to the module that uses them.",
				],
				Verify = [
					"Are the hot types stable values and enums (fine), or services that keep changing (the real problem)?",
					"Does the module hold one concept, or several unrelated ones?",
				],
				Nodes = [module.Path],
			});
		}
	}

	List<(Node Type, int Modules)> TypeFanIn() {
		return _graph.Edges.Where(e => CouplingKinds.Contains(e.Kind))
			.GroupBy(e => e.Target)
			.Select(g => (Type: _graph.Nodes[g.Key], Modules: g.Select(e => ModuleOf(_graph.Nodes[e.Source])).Where(m => m != ModuleOf(_graph.Nodes[g.Key])).Distinct().Count()))
			.ToList();
	}

	/// Large types many modules reach into, or that reach into many modules.
	void GodTypes() {
		foreach (var (type, modules) in TypeFanIn().Where(x => x.Modules >= 15 && x.Type.Loc >= 400 && x.Type.Kind is not "enum" and not "interface")) {
			Add(new Candidate {
				Id = $"god-type-in:{type.Path}",
				Category = "god-type",
				Score = Math.Clamp(30 + modules + type.Loc / 200, 30, 80),
				Title = $"{type.Name} ({type.Loc} lines) is used directly by {modules} modules",
				Why = $"A large type with many users tends to collect unrelated responsibilities, and each change to it reaches {modules} modules.",
				Evidence = [$"`{type.File}`"],
				FixShapes = ["Split it by the groups of members each kind of caller uses.", "Move members only one module uses into that module."],
				Verify = ["Do callers use different, separable parts of it?", "Is it a cohesive model or a grab bag?"],
				Nodes = [type.Path],
			});
		}
		var fanOut = _graph.Edges.Where(e => e.Kind == "ref")
			.GroupBy(e => e.Source)
			.Select(g => (Type: _graph.Nodes[g.Key], Types: g.Count(), Modules: g.Select(e => ModuleOf(_graph.Nodes[e.Target])).Distinct().Count()));
		foreach (var (type, types, modules) in fanOut.Where(x => x.Types >= 40 && x.Modules >= 12)) {
			Add(new Candidate {
				Id = $"god-type-out:{type.Path}",
				Category = "god-type",
				Score = Math.Clamp(25 + modules + types / 10, 25, 70),
				Title = $"{type.Name} ({type.Loc} lines) uses {types} types from {modules} modules",
				Why = "A type that reaches into this many modules is usually orchestrating too much, and breaks whenever any of them changes.",
				Evidence = [$"`{type.File}`"],
				FixShapes = ["Split by workflow step.", "Have the modules it calls publish or handle messages instead of being called one by one."],
				Verify = ["Is it a composition root or registration (fine) or business logic (a problem)?"],
				Nodes = [type.Path],
			});
		}
	}

	void SharedTableWrites() {
		var groups = _graph.Edges.Where(e => e.Kind == "db-write")
			.GroupBy(e => e.Target)
			.Select(g => (Table: _graph.Nodes[g.Key], Writers: g.GroupBy(e => ModuleOf(_graph.Nodes[e.Source])).ToList()))
			.Where(t => t.Writers.Count > 1);
		foreach (var (table, writers) in groups) {
			var owner = _graph.Nodes[table.Parent].Name;
			Add(new Candidate {
				Id = $"shared-table-write:{table.Name}",
				Category = "shared-table-write",
				Score = Math.Clamp(25 + 8 * writers.Count, 30, 85),
				Title = $"{table.Name} is written by {writers.Count} modules",
				Why = $"Several writers share the table's rules (columns, invariants, audit) without one place that enforces them. Its schema group is {owner}. "
					+ $"Writers: {string.Join(", ", writers.Select(w => $"{w.Key.Path} ({w.Count()} types)"))}.",
				Evidence = writers.SelectMany(w => EvidenceFor(w, 2)).Take(8).ToList(),
				FixShapes = [
					"Give the table one owning module and have the others call its handler or publish a message to it.",
					"If a writer is a migration, seed, import or sync, leave it: that is deliberate.",
				],
				Verify = [
					"Is each extra writer a one-off (upgrade, seed, test support) or ongoing business logic?",
					"Do the writers set the same columns the same way?",
				],
				Nodes = writers.Select(w => w.Key.Path).Prepend(table.Path).ToList(),
			});
		}
	}

	void ApiWritesTables() {
		if (Profile.Current.ApiPrefix is not { } api) {
			return;
		}
		var apiName = Profile.Current.Projects.First(p => p.Prefix == api).Name;
		foreach (var group in _graph.Edges.Where(e => e.Kind == "db-write" && _graph.Nodes[e.Source].Path.StartsWith(api + "/")).GroupBy(e => e.Source)) {
			var node = _graph.Nodes[group.Key];
			Add(new Candidate {
				Id = $"api-writes-table:{node.Path}",
				Category = "api-writes-table",
				Score = 45,
				Title = $"{node.Name} in {apiName} writes {string.Join(", ", group.Select(e => _graph.Nodes[e.Target].Name).Distinct())} directly",
				Why = "Writes from the API layer skip the core handlers, so their rules, audit and messages are not applied in one place.",
				Evidence = EvidenceFor(group).ToList(),
				FixShapes = ["Move the write into a domain handler and invoke it from the controller."],
				Verify = ["Is it infrastructure (token store, logging) rather than domain data?"],
				Nodes = [node.Path],
			});
		}
	}

	/// A core module whose callers in other core modules reach a large share of its types:
	/// the opposite of a deep module, so its internals are everybody's business.
	void ShallowModules() {
		var exposedToCore = ExposedTypes(coreOnly: true);
		foreach (var (module, m) in Modules) {
			if (!Profile.Current.IsMain(module.Path) || m.Types < 10 || m.Lines < 800 || m.CoreUsers < 3) {
				continue;
			}
			var share = (double)m.ExposedToCore / m.Types;
			if (share < 0.4) {
				continue;
			}
			var types = exposedToCore[module];
			var behaviour = types.Keys.Count(t => t.Kind is "type" or "handler" or "actor" && !t.Abstract);
			var widest = types.OrderByDescending(x => x.Value.Count).ThenByDescending(x => x.Key.Loc).Take(6)
				.Select(x => $"`{x.Key.Name}` ({x.Key.Kind}, {x.Key.Loc} lines) used by {x.Value.Count} core modules: {string.Join(", ", x.Value.Select(v => v.Path).Order(StringComparer.Ordinal).Take(4))}{(x.Value.Count > 4 ? ", …" : "")}");
			var reachers = types.SelectMany(x => x.Value.Select(user => (user, type: x.Key)))
				.GroupBy(x => x.user)
				.OrderByDescending(g => g.Count())
				.Take(3)
				.Select(g => $"{g.Key.Path} uses {g.Count()} of its types; for example {EvidenceFor(_pairs[(g.Key, module)], 1).FirstOrDefault() ?? "(no sample)"}");
			Add(new Candidate {
				Id = $"shallow-module:{module.Path}",
				Category = "shallow-module",
				Score = (int)Math.Clamp(20 + share * 30 + Math.Min(m.CoreUsers, 30) + behaviour / 4, 25, 75),
				Title = $"{module.Path} is shallow: other core modules use {m.ExposedToCore} of its {m.Types} types ({Math.Round(share * 100)}%), {m.Depth} lines per used type",
				Why = $"{m.CoreUsers} core modules reach into {m.ExposedToCore} of its types, {behaviour} of them concrete classes, handlers or actors rather than "
					+ "values, enums or interfaces. A deep module hides a lot of code behind a few entry points; a shallow one lets its users depend on its "
					+ "internals, so changing them means changing the users too.",
				Evidence = widest.Concat(reachers).ToList(),
				FixShapes = [
					$"Give {module.Path} a few entry points (a service, a handler, a message) and make the rest internal.",
					"Move types only one outside module uses into that module.",
					"If it is a shared kit of values and enums by design, it is deliberate.",
				],
				Verify = [
					"Are the used types plain values, DTOs, enums or message records (a module's interface by design), or services and helpers holding its logic?",
					"Do outside modules reproduce its rules by calling several of its pieces in sequence, where one call should do?",
				],
				Nodes = [module.Path],
			});
		}
	}

	// ---- output ----------------------------------------------------------

	public string ToJson(string commit) {
		var payload = new {
			commit,
			generatedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm 'UTC'"),
			modules = Modules.Values.OrderBy(m => m.Module, StringComparer.Ordinal),
			candidates = Candidates.Select(c => new {
				c.Id,
				c.Category,
				c.Score,
				c.Title,
				c.Why,
				c.Evidence,
				c.FixShapes,
				c.Verify,
				c.Nodes,
			}),
		};
		return JsonSerializer.Serialize(payload, new JsonSerializerOptions {
			PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
			DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
			WriteIndented = true,
			Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		});
	}

	public string ToMarkdown(string commit, int maxCandidates = 60) {
		var md = new StringBuilder();
		var open = Candidates;

		md.AppendLine($"# {Profile.Current.Name} architecture report");
		md.AppendLine();
		md.AppendLine($"Commit `{commit}`, generated {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC by `tools/arch-map`. ");
		md.AppendLine("Every entry below is a **candidate**: the scan's evidence that something may be wrong. Judge each one by reading the cited code "
			+ "(see the arch-map skill), and double-check before calling it a problem. `arch-report.json` has every candidate; this file shows the top ones.");
		md.AppendLine();

		md.AppendLine("## Summary");
		md.AppendLine();
		md.AppendLine("| Category | Candidates |");
		md.AppendLine("| --- | ---: |");
		foreach (var group in Candidates.GroupBy(c => c.Category).OrderByDescending(g => g.Max(c => c.Score))) {
			md.AppendLine($"| {group.Key} | {group.Count()} |");
		}
		md.AppendLine();

		md.AppendLine("## Module coupling");
		md.AppendLine();
		md.AppendLine("Uses / Used by count other modules (type references, bus messages and actor sends). Instability = uses ÷ (uses + used by). "
			+ "Abstract = share of interfaces and abstract classes. Distance = |abstract + instability − 1|: high with low instability means heavily used and rigid. "
			+ "Exposed = its types other core modules use directly (any code module, API included, in brackets). "
			+ "Depth = lines per exposed type: high is a deep module, low a shallow one.");
		md.AppendLine();
		md.AppendLine("| Module | Lines | Used by | Uses | Instability | Abstract | Distance | Cycle | Exposed | Depth |");
		md.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
		foreach (var m in Modules.Values.Where(m => m.Lines >= 300).OrderByDescending(m => m.UsedBy).ThenBy(m => m.Module, StringComparer.Ordinal)) {
			md.AppendLine($"| {m.Module} | {m.Lines:N0} | {m.UsedBy} | {m.Uses} | {m.Instability:0.00} | {m.Abstractness:0.00} | {m.Distance:0.00} | {(m.CycleSize > 0 ? m.CycleSize : "")} | {m.ExposedToCore} ({m.Exposed}) | {m.Depth} |");
		}
		md.AppendLine();

		md.AppendLine($"## Candidates ({open.Count}, top {Math.Min(maxCandidates, open.Count)} shown)");
		md.AppendLine();
		foreach (var c in open.Take(maxCandidates)) {
			md.AppendLine($"### {c.Title}");
			md.AppendLine();
			md.AppendLine($"`{c.Id}` · {c.Category} · score {c.Score}");
			md.AppendLine();
			md.AppendLine(c.Why);
			md.AppendLine();
			if (c.Evidence.Count > 0) {
				md.AppendLine("Evidence:");
				md.AppendLine();
				foreach (var e in c.Evidence) {
					md.AppendLine($"- {e}");
				}
				md.AppendLine();
			}
			md.AppendLine("Typical fixes: " + string.Join(" / ", c.FixShapes));
			md.AppendLine();
			md.AppendLine("Check: " + string.Join(" ", c.Verify));
			md.AppendLine();
		}

		return md.ToString();
	}
}
