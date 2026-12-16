namespace ArchMap;

using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

public class Violation {
	public string Text { get; init; } = "";
	public int? FromId { get; init; }
	public int? ToId { get; init; }
	public Evidence? At { get; init; }
}

public class RuleResult {
	public string Name { get; init; } = "";
	public string Type { get; init; } = "";
	public bool Passed { get; init; }
	/// One sentence a person can read: what was checked and what was found.
	public string Summary { get; init; } = "";
	/// Why the rule exists, as its author wrote it.
	public string? Why { get; init; }
	public List<Violation> Violations { get; init; } = new();
}

/// A rules file:
///
///   scope: Shop.Domain/Orders           # or a list
///   rules:
///     - must-not-depend-on: [Shop.Domain/Billing]
///       why: Billing reads orders, never the other way round.
///     - entry-points-only: ["*Handler", "*Request", "*Response"]
///     - class-limits: { wmc: 60, lcom4: 2, method-complexity: 15, parameters: 6 }
///     - ai: Order totals are computed in one place.
public class RuleSet {
	public List<string> Scope { get; } = new();
	public List<Rule> Rules { get; } = new();
	public List<string> AiRules { get; } = new();
	public List<string> Errors { get; } = new();

	public static readonly string[] Types = [
		"must-not-depend-on", "must-not-be-used-by", "entry-points-only", "writes-only-tables",
		"tables-written-only-here", "no-two-way-dependencies", "min-depth", "class-limits", "ai",
	];

	public static RuleSet Parse(string yaml) {
		var set = new RuleSet();
		if (string.IsNullOrWhiteSpace(yaml)) {
			return set;
		}
		var stream = new YamlStream();
		try {
			stream.Load(new StringReader(yaml));
		} catch (Exception e) {
			set.Errors.Add($"The rules are not valid YAML: {e.Message}");
			return set;
		}
		if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root) {
			set.Errors.Add("The rules file should be a map with `scope:` and `rules:`.");
			return set;
		}
		foreach (var (key, value) in root.Children) {
			switch (key.ToString()) {
				case "scope":
					set.Scope.AddRange(Strings(value));
					break;
				case "rules":
					if (value is not YamlSequenceNode list) {
						set.Errors.Add("`rules:` should be a list, each item starting with `- `.");
						break;
					}
					foreach (var item in list) {
						set.Add(item);
					}
					break;
				default:
					set.Errors.Add($"Unknown key `{key}`: a rules file has `scope:` and `rules:`.");
					break;
			}
		}
		return set;
	}

	void Add(YamlNode item) {
		if (item is not YamlMappingNode map) {
			Errors.Add($"Rule `{item}` should be a map such as `- must-not-depend-on: [Shop.Domain/Billing]`.");
			return;
		}
		string? name = null;
		string? why = null;
		string? type = null;
		YamlNode? value = null;
		foreach (var (k, v) in map.Children) {
			var key = k.ToString();
			if (key == "name") {
				name = v.ToString();
			} else if (key == "why") {
				why = v.ToString();
			} else if (Types.Contains(key)) {
				type = key;
				value = v;
			} else {
				Errors.Add($"Unknown rule `{key}`. Known rules: {string.Join(", ", Types)}.");
				return;
			}
		}
		if (type == null || value == null) {
			Errors.Add("A rule needs one of: " + string.Join(", ", Types) + ".");
			return;
		}
		if (type == "ai") {
			AiRules.Add(value.ToString());
			return;
		}
		Rules.Add(new Rule(type, name, why, value));
	}

	public static List<string> Strings(YamlNode node) => node switch {
		YamlSequenceNode seq => seq.Children.Select(c => c.ToString()).ToList(),
		_ => [node.ToString()],
	};
}

public class Rule(string type, string? name, string? why, YamlNode value) {
	const int MaxShown = 25;

	public string Type => type;

	public RuleResult Check(Analyzer a, AnalysisResult analysis) {
		var scope = analysis.Scope;
		bool InScope(Node n) => scope.Any(s => Analyzer.Inside(n.Path, s));
		var scopeName = string.Join(", ", scope);
		return type switch {
			"must-not-depend-on" => DependsOn(a, InScope, scopeName, outward: true),
			"must-not-be-used-by" => DependsOn(a, InScope, scopeName, outward: false),
			"entry-points-only" => EntryPoints(a, InScope, scopeName),
			"writes-only-tables" => WritesOnly(a, InScope, scopeName),
			"tables-written-only-here" => WrittenOnlyHere(a, InScope, scopeName),
			"no-two-way-dependencies" => TwoWay(analysis, scopeName),
			"min-depth" => MinDepth(analysis),
			"class-limits" => ClassLimits(analysis),
			_ => Result(false, $"Rule type {type} is not known.", []),
		};
	}

	RuleResult Result(bool passed, string summary, List<Violation> violations, string? defaultName = null) => new() {
		Name = name ?? defaultName ?? type,
		Type = type,
		Passed = passed,
		Summary = summary,
		Why = why,
		Violations = violations.Take(MaxShown).ToList(),
	};

	static Regex Glob(string pattern) => new("^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase);

	/// A path pattern matches a node inside it: Shop.Domain/Billing matches Shop.Domain/Billing/X/Y.
	static bool PathMatches(string path, string pattern)
		=> pattern.Contains('*') ? Glob(pattern).IsMatch(path) || Glob(pattern + "/*").IsMatch(path) : Analyzer.Inside(path, pattern);

	static string Where(Evidence? at) => at == null ? "" : $" at {at.File}:{at.Line}";

	RuleResult DependsOn(Analyzer a, Func<Node, bool> inScope, string scopeName, bool outward) {
		var patterns = RuleSet.Strings(value);
		var g = a.Graph;
		var hits = a.Coupling
			.Select(e => (Edge: e, From: g.Nodes[e.Source], To: g.Nodes[e.Target]))
			.Where(x => outward
				? inScope(x.From) && !inScope(x.To) && patterns.Any(p => PathMatches(x.To.Path, p))
				: inScope(x.To) && !inScope(x.From) && patterns.Any(p => PathMatches(x.From.Path, p)))
			.ToList();
		var verb = outward ? "must not depend on" : "must not be used by";
		var title = $"{scopeName} {verb} {string.Join(", ", patterns)}";
		if (hits.Count == 0) {
			return Result(true, $"{title}: no links found.", [], title);
		}
		var classes = hits.Select(h => outward ? h.From : h.To).Distinct().Count();
		var targets = hits.GroupBy(h => outward ? h.To.Path : h.From.Path).Count();
		var violations = hits.OrderByDescending(h => h.Edge.Count).Select(h => new Violation {
			Text = $"{h.From.Name} → {h.To.Name} ({h.Edge.Kind}{(h.Edge.Via.Count > 0 ? $" via {string.Join(", ", h.Edge.Via.Take(3))}" : "")}){Where(h.Edge.Samples.FirstOrDefault())}",
			FromId = h.From.Id,
			ToId = h.To.Id,
			At = h.Edge.Samples.FirstOrDefault(),
		}).ToList();
		return Result(false, outward
			? $"{title}, but {classes} of its classes use {targets} types there ({hits.Count} links)."
			: $"{title}, but {classes} of its classes are used by {targets} types there ({hits.Count} links).", violations, title);
	}

	RuleResult EntryPoints(Analyzer a, Func<Node, bool> inScope, string scopeName) {
		var patterns = RuleSet.Strings(value).Select(Glob).ToList();
		var title = $"Outside code uses {scopeName} only through {string.Join(", ", RuleSet.Strings(value))}";
		var uses = a.Scan.MemberUses.Where(u => inScope(u.Target) && !inScope(u.From) && Analyzer.IsCodeNode(u.From)).ToList();
		var bad = uses.Where(u => !patterns.Any(p => p.IsMatch(u.Target.Name.Split('<')[0]))).ToList();
		if (bad.Count == 0) {
			return Result(true, $"{title}: all {uses.Count} outside uses go through them.", [], title);
		}
		// Worst first: services and helpers used from the most places, then data and enums.
		var isData = (Node t) => a.Scan.Classes.GetValueOrDefault(t) is not { } f || f.IsData || f.Enum;
		var reach = bad.GroupBy(u => u.Target).ToDictionary(g => g.Key, g => g.Select(u => u.From).Distinct().Count());
		var types = reach.OrderBy(r => isData(r.Key)).ThenByDescending(r => r.Value).Select(r => r.Key).ToList();
		var violations = bad.GroupBy(u => (u.From, u.Target))
			.OrderBy(g => isData(g.Key.Target)).ThenByDescending(g => reach[g.Key.Target]).ThenBy(g => g.Key.Target.Name, StringComparer.Ordinal)
			.Select(g => new Violation {
			Text = $"{g.Key.From.Name} uses {g.Key.Target.Name}{(g.Any(u => u.Member is not "" and not ".state") ? "." + string.Join(", .", g.Where(u => u.Member is not "" and not ".state").Select(u => u.Member == ".ctor" ? "new" : u.Member).Take(4)) : "")}{Where(g.First().At)}",
			FromId = g.Key.From.Id,
			ToId = g.Key.Target.Id,
			At = g.First().At,
		}).ToList();
		return Result(false,
			$"{title}, but outside code reaches {types.Count} other types: {string.Join(", ", types.Take(6).Select(t => t.Name))}{(types.Count > 6 ? ", …" : "")} ({bad.Count} of {uses.Count} uses).",
			violations, title);
	}

	RuleResult WritesOnly(Analyzer a, Func<Node, bool> inScope, string scopeName) {
		var patterns = RuleSet.Strings(value).Select(Glob).ToList();
		var g = a.Graph;
		var title = $"{scopeName} writes only {string.Join(", ", RuleSet.Strings(value))}";
		var bad = g.Edges.Where(e => e.Kind == "db-write" && inScope(g.Nodes[e.Source]) && !patterns.Any(p => p.IsMatch(g.Nodes[e.Target].Name))).ToList();
		if (bad.Count == 0) {
			return Result(true, $"{title}: no other table is written.", [], title);
		}
		var tables = bad.Select(e => g.Nodes[e.Target].Name).Distinct().ToList();
		return Result(false, $"{title}, but it also writes {string.Join(", ", tables)}.", bad.Select(e => new Violation {
			Text = $"{g.Nodes[e.Source].Name} writes {g.Nodes[e.Target].Name}{Where(e.Samples.FirstOrDefault())}",
			FromId = e.Source,
			ToId = e.Target,
			At = e.Samples.FirstOrDefault(),
		}).ToList(), title);
	}

	RuleResult WrittenOnlyHere(Analyzer a, Func<Node, bool> inScope, string scopeName) {
		var patterns = RuleSet.Strings(value).Select(Glob).ToList();
		var g = a.Graph;
		var title = $"Only {scopeName} writes {string.Join(", ", RuleSet.Strings(value))}";
		var bad = g.Edges.Where(e => e.Kind == "db-write" && !inScope(g.Nodes[e.Source]) && Analyzer.IsCodeNode(g.Nodes[e.Source]) && patterns.Any(p => p.IsMatch(g.Nodes[e.Target].Name))).ToList();
		if (bad.Count == 0) {
			return Result(true, $"{title}: nothing else writes them.", [], title);
		}
		var writers = bad.Select(e => Analyzer.NeighbourOf(g.Nodes[e.Source].Path, "")).Distinct().ToList();
		return Result(false, $"{title}, but {string.Join(", ", writers)} also write{(writers.Count == 1 ? "s" : "")} them ({bad.Count} places).", bad.Select(e => new Violation {
			Text = $"{g.Nodes[e.Source].Path} writes {g.Nodes[e.Target].Name}{Where(e.Samples.FirstOrDefault())}",
			FromId = e.Source,
			ToId = e.Target,
			At = e.Samples.FirstOrDefault(),
		}).ToList(), title);
	}

	RuleResult TwoWay(AnalysisResult analysis, string scopeName) {
		var title = $"{scopeName} has no two-way dependencies";
		var units = analysis.Units.Where(u => analysis.Scope.Contains(u.Path)).ToList();
		var bad = units.SelectMany(u => u.TwoWay.Select(other => (u, other))).ToList();
		if (bad.Count == 0) {
			return Result(true, $"{title}: nothing it uses also uses it.", [], title);
		}
		return Result(false, $"{title}, but it and {string.Join(", ", bad.Select(b => b.other))} use each other.", bad.Select(b => new Violation {
			Text = $"{b.u.Path} uses {b.other} ({b.u.Uses.First(x => x.Path == b.other).Links} links), and {b.other} uses it back ({b.u.UsedBy.First(x => x.Path == b.other).Links} links)",
		}).ToList(), title);
	}

	RuleResult MinDepth(AnalysisResult analysis) {
		var min = int.TryParse(value.ToString(), out var n) ? n : Analyzer.DeepAt;
		// The modules named in scope; their subfolders' "outside" includes their siblings, so they are not judged here.
		var units = analysis.Units.Where(u => analysis.Scope.Contains(u.Path)).ToList();
		var title = $"{string.Join(", ", units.Select(u => u.Path))} {(units.Count == 1 ? "has" : "have")} depth {min} or more";
		var bad = units.Where(u => u.Depth != null && u.Depth < min && u.Class != "data").ToList();
		if (bad.Count == 0) {
			return Result(true, $"{title}: {string.Join(", ", units.Select(u => $"{u.Path} is {u.Depth}"))}.", [], title);
		}
		return Result(false, $"{title}, but {string.Join(", ", bad.Select(u => $"{u.Path} is {u.Depth}: {u.Lines:N0} lines behind {u.Interface} entry points used from {u.UsedBy.Count} modules"))}.", bad.Select(u => new Violation {
			Text = $"{u.Path}: {u.Lines:N0} lines behind {u.Interface} entry points = depth {u.Depth}. Most used: {string.Join(", ", u.TopInterface.Take(4).Select(e => $"{e.Name} ({e.Users})"))}",
			ToId = u.Id,
		}).ToList(), title);
	}

	RuleResult ClassLimits(AnalysisResult analysis) {
		var limits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		if (value is YamlMappingNode map) {
			foreach (var (k, v) in map.Children) {
				if (int.TryParse(v.ToString(), out var limit)) {
					limits[k.ToString()] = limit;
				}
			}
		}
		var checks = new (string Key, string Label, Func<ClassResult, int?> Get)[] {
			("wmc", "complexity (WMC)", c => c.Wmc),
			("lcom4", "unrelated method groups (LCOM4)", c => c.Lcom4),
			("method-complexity", "complexity of one method", c => c.MaxComplexity),
			("parameters", "parameters", c => c.MaxParameters),
			("lines", "lines", c => c.Lines),
			("uses", "types used", c => c.Uses),
			("inheritance", "base classes", c => c.Inheritance),
		};
		var title = "Classes stay within " + string.Join(", ", limits.Select(l => $"{l.Key} {l.Value}"));
		var violations = new List<Violation>();
		foreach (var c in analysis.Classes) {
			foreach (var (key, label, get) in checks) {
				if (limits.TryGetValue(key, out var limit) && get(c) is { } actual && actual > limit) {
					var at = key == "method-complexity" ? c.MostComplexAt : null;
					violations.Add(new Violation {
						Text = $"{c.Name}: {label} {actual}, limit {limit}{(key == "method-complexity" ? $" ({c.MostComplex})" : "")}{(at != null ? Where(at) : c.File != null ? $" in {c.File}" : "")}",
						ToId = c.Id,
						At = at,
					});
				}
			}
		}
		if (violations.Count == 0) {
			return Result(true, $"{title}: all {analysis.Classes.Count} classes pass.", [], title);
		}
		var classes = violations.Select(v => v.ToId).Distinct().Count();
		return Result(false, $"{title}, but {classes} of {analysis.Classes.Count} classes go over ({violations.Count} limits broken).", violations, title);
	}
}
