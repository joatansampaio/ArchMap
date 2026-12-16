namespace ArchMap;

using System.Text;

public class Place {
	public string Text { get; init; } = "";
	/// The class that does it, and what is wrong there. The page groups places by these two.
	public string? Who { get; init; }
	public string? Note { get; init; }
	public Evidence? At { get; init; }
	public int? FromId { get; init; }
	public int? ToId { get; init; }
}

/// One thing that is wrong, said plainly: what, why it matters, where, and what to do.
public class Problem {
	public string Id { get; init; } = "";
	public string Kind { get; init; } = "";
	public string Severity { get; init; } = "medium";
	public string Title { get; init; } = "";
	public string Why { get; init; } = "";
	public string Fix { get; init; } = "";
	public List<Place> Places { get; init; } = new();
	public List<int> Nodes { get; init; } = new();
}

public class ProblemList {
	public string Commit { get; set; } = "";
	public List<Problem> Problems { get; set; } = new();
}

/// The scan anyone can run with one button: the few checks that find real, explainable problems.
public static class Problems {
	public static readonly Dictionary<string, string> Kinds = new() {
		[AiContract.Kind] = "Breaks an AI contract",
		["foreign-table-write"] = "Writes another module's table",
		["two-way"] = "Two modules use each other",
		["shallow-module"] = "Shallow module",
		["god-class"] = "God class",
	};

	static string[] SchemaWriters => Profile.Current.SchemaWriters;

	public static ProblemList Find(Analyzer a) {
		var all = new List<Problem>(a.Scan.ContractProblems);
		all.AddRange(ForeignTableWrites(a));
		all.AddRange(TwoWay(a));
		var core = a.Run([.. Profile.Current.Main], null);
		all.AddRange(Shallow(core));
		all.AddRange(GodClasses(core));
		return new ProblemList {
			Commit = a.Commit,
			Problems = all
				.OrderBy(p => p.Severity switch { "high" => 0, "medium" => 1, _ => 2 })
				.ThenBy(p => Kinds.Keys.ToList().IndexOf(p.Kind))
				.ThenByDescending(p => p.Kind is "foreign-table-write" or "two-way" ? p.Places.Count : 0)
				.ToList(),
		};
	}

	static string ModuleOf(Node n) => Analyzer.NeighbourOf(n.Path, "");

	static string Where(Evidence? at) => at == null ? "" : $" at {at.File}:{at.Line}";

	static string Plural(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";

	/// A process-wide cache in the owner module that holds rows of this table: a static clear method
	/// (ClearCache, Invalidate*) whose cache field is also used by a method that reads the table,
	/// directly or through a method it calls. A method for tests does not count.
	static (Node Type, MethodFact Method)? CacheOf(Analyzer a, string owner, string table) {
		foreach (var c in a.Scan.Classes.Values.Where(c => Analyzer.Inside(c.Node.Path, owner))) {
			foreach (var clear in c.Methods.Where(m => m.Static && (m.Name.Contains("ClearCache") || m.Name.StartsWith("Invalidate")) && !m.Name.Contains("Test"))) {
				var reads = a.Scan.TableUses.Where(u => u.From == c.Node && !u.Write && u.Table.Equals(table, StringComparison.OrdinalIgnoreCase)).ToList();
				bool ReadsIn(MethodFact m) => reads.Any(r => r.At.File == m.At.File && r.At.Line >= m.At.Line && r.At.Line < m.At.Line + m.Lines);
				var users = c.Methods.Where(m => m != clear && m.Touches.Overlaps(clear.Touches)).ToList();
				foreach (var m in users) {
					var reachable = c.Methods.Where(x => x == m || m.Calls.Contains(x.Name)).ToList();
					if (reachable.Any(ReadsIn)) {
						return (c.Node, clear);
					}
				}
			}
		}
		return null;
	}

	/// The line of a raw SQL write that names the table (update X, insert into X, delete from X), so the
	/// page shows the statement and not the line where the SQL text starts.
	static Evidence WithStatement(TableUse w, string table) {
		if (w.Sql == null) {
			return w.At;
		}
		var line = w.Sql.Split('\n').Select(l => l.Trim()).FirstOrDefault(l =>
			System.Text.RegularExpressions.Regex.IsMatch(l, $@"\b(update|insert\s+into|delete\s+from|merge(\s+into)?)\s+(\[?dbo\]?\.)?\[?{System.Text.RegularExpressions.Regex.Escape(table)}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
		return line == null ? w.At : w.At with { Code = line };
	}

	/// A table belongs to the module that declares its entity class. Other modules writing it
	/// skip the owner's rules: its audit fields, and the cache it keeps in front of the table.
	static IEnumerable<Problem> ForeignTableWrites(Analyzer a) {
		var g = a.Graph;
		foreach (var (table, entity) in a.Scan.TableEntities.OrderBy(t => t.Key, StringComparer.Ordinal)) {
			if (!a.Scan.Tables.TryGetValue(table, out var tableNode)) {
				continue;
			}
			var owner = ModuleOf(entity);
			var writes = a.Scan.TableUses.Where(u => u.Write && u.Table.Equals(table, StringComparison.OrdinalIgnoreCase)).ToList();
			var foreign = writes.Where(w => ModuleOf(w.From) != owner && Analyzer.IsCodeNode(w.From) && !SchemaWriters.Any(s => Analyzer.Inside(w.From.Path, s))).ToList();
			if (foreign.Count == 0) {
				continue;
			}
			var ownerWriters = writes.Where(w => ModuleOf(w.From) == owner).Select(w => w.From.Name).Distinct().Take(4).ToList();
			var cache = CacheOf(a, owner, table);
			bool Clears(Node writer) => cache is { } c && a.UsesOf(c.Type).Any(u => u.From == writer && u.Member == c.Method.Name);
			// Who-changed-it: the entity has UpdatedUserId, and a raw SQL write does not set it.
			var auditField = a.Scan.Classes.GetValueOrDefault(entity)?.PropertyNames.FirstOrDefault(n => n is "UpdatedUserId" or "ModifiedByUserId" or "UpdatedBy");
			bool SkipsAudit(TableUse w) => auditField != null && w.Sql != null && !w.Sql.Contains(auditField, StringComparison.OrdinalIgnoreCase)
				&& System.Text.RegularExpressions.Regex.IsMatch(w.Sql, @"\b(update|insert)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

			var stale = cache != null ? foreign.Where(w => !Clears(w.From)).ToList() : [];
			var unaudited = foreign.Where(SkipsAudit).ToList();
			var modules = foreign.Select(w => ModuleOf(w.From)).Distinct().ToList();
			var use = ownerWriters.Count > 0 ? $" {string.Join(", ", ownerWriters)} already write{(ownerWriters.Count == 1 ? "s" : "")} it there." : "";

			var places = foreign
				.OrderBy(w => stale.Contains(w) || unaudited.Contains(w) ? 0 : 1).ThenBy(w => w.From.Path, StringComparer.Ordinal)
				.Select(w => {
					var notes = new List<string>();
					if (stale.Contains(w)) {
						notes.Add($"never calls {cache!.Value.Type.Name}.{cache.Value.Method.Name}");
					}
					if (unaudited.Contains(w)) {
						notes.Add($"does not set {auditField}");
					}
					return new Place {
						Text = $"{w.From.Path} writes {table}{Where(w.At)}{(notes.Count > 0 ? $": {string.Join(", ", notes)}" : "")}",
						Who = w.From.Path,
						Note = notes.Count > 0 ? $"writes {table}, {string.Join(", ", notes)}" : $"writes {table}",
						At = WithStatement(w, table),
						FromId = w.From.Id,
						ToId = tableNode.Id,
					};
				})
				.GroupBy(p => p.Text).Select(g => g.First()).ToList();

			var harms = new List<string>();
			if (stale.Count > 0) {
				var c = cache!.Value;
				harms.Add($"{owner} keeps a cache in front of {table} and clears it with {c.Type.Name}.{c.Method.Name}{Where(c.Method.At)}. "
					+ $"{Plural(stale.Select(w => w.From).Distinct().Count(), "writer outside " + owner + " never calls", "writers outside " + owner + " never call")} it, so readers see old values until the cache expires.");
			}
			if (unaudited.Count > 0) {
				harms.Add($"{Plural(unaudited.Count, "write from outside does", "writes from outside do")} not set {auditField}, so the record loses who made the change.");
			}
			var severity = stale.Count > 0 ? "high" : unaudited.Count > 0 || modules.Count >= 3 ? "medium" : "low";
			var title = stale.Count > 0
				? $"{Plural(stale.Select(w => ModuleOf(w.From)).Distinct().Count(), "module writes", "modules write")} {table} behind {owner}'s cache"
				: unaudited.Count > 0
					? $"{string.Join(", ", unaudited.Select(w => ModuleOf(w.From)).Distinct())} change{(unaudited.Select(w => ModuleOf(w.From)).Distinct().Count() == 1 ? "s" : "")} {table} without the audit fields {owner} keeps"
					: $"{string.Join(", ", modules)} write{(modules.Count == 1 ? "s" : "")} {table}, which belongs to {owner}";
			yield return new Problem {
				Id = $"foreign-table-write:{table}",
				Kind = "foreign-table-write",
				Severity = severity,
				Title = title,
				Why = $"{table} belongs to {owner}: its entity {entity.Name} lives there.{use} "
					+ (harms.Count > 0 ? string.Join(" ", harms) + " " : "")
					+ $"Writing it from {Plural(modules.Count, "other module", "other modules")} skips {owner}'s rules and ties them to its storage.",
				Fix = $"Give {owner} the operation the other modules need (save, delete, disable){(cache != null ? ", have it clear the cache" : "")}{(auditField != null ? $", have it set {auditField}" : "")}, and call it instead of writing {table}.",
				Places = places,
				Nodes = [entity.Id, tableNode.Id],
			};
		}
	}

	/// Two modules that use each other, where one direction is small: those few uses are usually the
	/// wrong way round, and removing them makes the dependency one-way again. One problem for each module
	/// that reaches back, so a low-level module that knows several features reads as one layering problem.
	/// Bus and mediator messages do not count: a sender does not depend on the module that handles the message.
	static IEnumerable<Problem> TwoWay(Analyzer a) {
		var g = a.Graph;
		bool Counts(Node n) => Analyzer.IsCodeNode(n) && Profile.Current.IsMain(n.Path) && !Analyzer.TestSupport.Any(t => Analyzer.Inside(n.Path, t));
		var pairs = g.Edges
			.Where(e => e.Kind is "ref" or "actor")
			.Select(e => (Edge: e, From: g.Nodes[e.Source], To: g.Nodes[e.Target]))
			.Where(x => Counts(x.From) && Counts(x.To))
			.Select(x => (x.Edge, x.From, x.To, A: ModuleOf(x.From), B: ModuleOf(x.To)))
			.Where(x => x.A != x.B && !x.A.EndsWith("/(root)") && !x.B.EndsWith("/(root)"))
			.ToLookup(x => (x.A, x.B));
		var backLinks = new List<(string From, string To, int Big, List<(Edge Edge, Node From, Node To, string A, string B)> Links)>();
		var seen = new HashSet<(string, string)>();
		foreach (var group in pairs) {
			var (a1, b1) = group.Key;
			if (!seen.Add((a1, b1)) || !seen.Add((b1, a1))) {
				continue;
			}
			var forward = group.ToList();
			var back = pairs[(b1, a1)].ToList();
			if (back.Count == 0) {
				continue;
			}
			// The small side is the one to remove: at most 5 class links and a fifth of the other side.
			var (small, big) = back.Count <= forward.Count ? (back, forward) : (forward, back);
			if (small.Count > 5 || small.Count * 5 > big.Count) {
				continue;
			}
			backLinks.Add((small[0].A, small[0].B, big.Count, small));
		}
		foreach (var byFrom in backLinks.GroupBy(b => b.From).OrderByDescending(b => b.Count())) {
			var from = byFrom.Key;
			var targets = byFrom.OrderBy(b => b.To, StringComparer.Ordinal).ToList();
			var links = targets.SelectMany(t => t.Links).ToList();
			var places = links.OrderBy(x => x.B, StringComparer.Ordinal).ThenBy(x => x.From.Path, StringComparer.Ordinal).Select(x => {
				var at = x.Edge.Samples.FirstOrDefault();
				var how = x.Edge.Kind == "actor" ? $"sends {string.Join(", ", x.Edge.Via)} to actor {x.To.Name} ({x.B})" : $"uses {x.To.Name} ({x.B})";
				return new Place { Text = $"{x.From.Path} {how}{Where(at)}", Who = x.From.Path, Note = how, At = at, FromId = x.From.Id, ToId = x.To.Id };
			}).ToList();
			var names = string.Join(", ", targets.Select(t => t.To));
			yield return new Problem {
				Id = $"two-way:{from}",
				Kind = "two-way",
				Severity = targets.Count >= 2 || links.Count <= 2 ? "medium" : "low",
				Title = targets.Count == 1
					? $"{from} reaches back into {targets[0].To}, which uses it ({Plural(links.Count, "link", "links")})"
					: $"{from} reaches back into {targets.Count} modules that use it: {names}",
				Why = $"Class links, theirs to {from} against {from}'s back to them: {string.Join(", ", targets.Select(t => $"{t.To} {t.Big} to {t.Links.Count}"))}. "
					+ "Two modules that use each other must change and be understood together, and the few back links are usually the wrong way round."
					+ (targets.Count >= 2 ? " A module that many features build on, but that also knows about some of them, is a layering problem." : ""),
				Fix = $"Remove the back {Plural(links.Count, "link", "links")} from {from}: move the code that needs {(targets.Count == 1 ? targets[0].To : "the feature")} into that module, pass the value in, or raise an event that the feature handles.",
				Places = places,
				Nodes = [g.Find(from)!.Id, .. targets.Select(t => g.Find(t.To)!.Id)],
			};
		}
	}

	static IEnumerable<Problem> Shallow(AnalysisResult core) {
		foreach (var u in core.Units.Where(u => u.Class == "shallow")) {
			yield return new Problem {
				Id = $"shallow-module:{u.Path}",
				Kind = "shallow-module",
				Severity = u.UsedBy.Count >= 10 ? "medium" : "low",
				Title = $"{u.Path} is shallow: {u.UsedBy.Count} modules use {u.Interface} of its entry points, {u.Depth} lines each",
				Why = u.Why + " A deep module hides a lot of code behind a few entry points; a shallow one makes its users depend on its details.",
				Fix = $"Give {u.Path} a few operations that do whole jobs, make the rest internal, and move types only one module uses into that module.",
				Places = u.TopInterface.Take(10).Select(e => new Place { Text = $"{e.Name} ({e.Kind}) used by {e.Users} module{(e.Users == 1 ? "" : "s")}{Where(e.At)}", At = e.At, ToId = u.Id }).ToList(),
				Nodes = [u.Id],
			};
		}
	}

	static IEnumerable<Problem> GodClasses(AnalysisResult core) {
		static string Names(List<string> methods) => methods.Count <= 6 ? string.Join(", ", methods) : $"{string.Join(", ", methods.Take(6))} and {methods.Count - 6} more";
		foreach (var c in core.Classes.Where(c => c.Class == "god class" && !Analyzer.TestSupport.Any(t => Analyzer.Inside(c.Path, t))).OrderByDescending(c => c.Wmc).Take(12)) {
			yield return new Problem {
				Id = $"god-class:{c.Path}",
				Kind = "god-class",
				// Big classes are known to everyone who works near them: a reference list, not news.
				Severity = "low",
				Title = $"{c.Name} does too much: {c.Lines:N0} lines, complexity {c.Wmc}",
				Why = string.Join("; ", c.Flags) + ". A class this size is hard to change safely, and most changes in its area touch it.",
				Fix = c.Lcom4 >= Analyzer.LowCohesion
					? $"Split it along its {c.Lcom4} groups of methods that share no state (listed below, biggest first): each big group is a class waiting to be extracted."
					: "Split it by job: move each group of related methods, with the data they use, into its own class.",
				Places = [
					.. c.Groups.Where(g => g.Lines >= 20).Take(8).Select((g, i) => new Place {
						Text = $"Group {i + 1}, {g.Lines} lines: {Names(g.Methods)}{Where(g.At)}",
						Who = c.Path,
						Note = $"group {i + 1} of {c.Groups.Count}, {g.Lines} lines: {Names(g.Methods)}",
						At = g.At,
						ToId = c.Id,
					}),
					.. c.MostComplexAt != null ? [new Place { Text = $"{c.MostComplex}, complexity {c.MaxComplexity}{Where(c.MostComplexAt)}", Who = c.Path, Note = $"most complex method: {c.MostComplex}, complexity {c.MaxComplexity}", At = c.MostComplexAt, ToId = c.Id }] : Array.Empty<Place>(),
				],
				Nodes = [c.Id],
			};
		}
	}

	public static string ToText(ProblemList list) {
		var sb = new StringBuilder();
		sb.AppendLine($"{list.Problems.Count} problems (commit {list.Commit})");
		foreach (var p in list.Problems) {
			sb.AppendLine();
			sb.AppendLine($"[{p.Severity}] {p.Title}");
			sb.AppendLine($"  Why: {p.Why}");
			sb.AppendLine($"  Fix: {p.Fix}");
			foreach (var place in p.Places.Take(8)) {
				sb.AppendLine($"  - {place.Text}");
			}
			if (p.Places.Count > 8) {
				sb.AppendLine($"  - and {p.Places.Count - 8} more");
			}
		}
		return sb.ToString();
	}
}
