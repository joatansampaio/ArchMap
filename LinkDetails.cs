namespace ArchMap;

/// One use behind a line on the map: who uses what, how, and where.
public record LinkItem(string From, string To, string What, string? File, int? Line, string? Code);

public class LinkDetail {
	public string From { get; init; } = "";
	public string To { get; init; } = "";
	public string Kind { get; init; } = "";
	/// What this kind of line means, in one sentence.
	public string Meaning { get; init; } = "";
	public int Total { get; init; }
	public List<LinkItem> Items { get; init; } = new();
}

/// Everything behind one line on the map, with file:line, for the click on a line.
public static class LinkDetails {
	const int MaxItems = 300;

	public static LinkDetail Find(Analyzer a, int fromId, int toId, string kind) {
		var g = a.Graph;
		var from = g.Nodes[fromId];
		var to = g.Nodes[toId];
		bool In(Node n, Node group) => group.Path == "" || Analyzer.Inside(n.Path, group.Path);

		var items = new List<LinkItem>();
		var meaning = "";
		switch (kind) {
			case "ref":
				meaning = $"Code in {from.Path} uses types of {to.Path} directly: it calls their methods, creates them or reads their properties.";
				items.AddRange(a.Scan.MemberUses
					.Where(u => In(u.From, from) && In(u.Target, to))
					.Select(u => new LinkItem(u.From.Path, u.Target.Path, Describe(u), u.At.File, u.At.Line, u.At.Code)));
				break;
			case "db-read":
			case "db-write":
				var write = kind == "db-write";
				meaning = $"Code in {from.Path} {(write ? "writes" : "reads")} the table directly, with SQL or the ORM.";
				items.AddRange(a.Scan.TableUses
					.Select(u => (Use: u, Table: a.Scan.Tables.GetValueOrDefault(u.Table)))
					.Where(x => x.Use.Write == write && x.Table != null && In(x.Use.From, from) && In(x.Table, to))
					.Select(x => x.Use)
					.Select(u => new LinkItem(u.From.Path, a.Scan.Tables[u.Table].Path, $"{(write ? "writes" : "reads")} {u.Table}", u.At.File, u.At.Line, u.Sql ?? u.At.Code)));
				break;
			default:
				meaning = kind switch {
					"message" => $"Code in {from.Path} publishes or sends a message (bus or mediator) that a handler in {to.Path} receives.",
					"actor" => $"Code in {from.Path} sends an Akka message (Tell or Ask) to an actor in {to.Path}.",
					_ => "",
				};
				foreach (var e in g.Edges.Where(e => e.Kind == kind && In(g.Nodes[e.Source], from) && In(g.Nodes[e.Target], to))) {
					var what = e.Via.Count > 0 ? $"sends {string.Join(", ", e.Via)}" : "sends a message";
					if (e.Samples.Count == 0) {
						items.Add(new LinkItem(g.Nodes[e.Source].Path, g.Nodes[e.Target].Path, what, null, null, null));
					}
					items.AddRange(e.Samples.Select(s => new LinkItem(g.Nodes[e.Source].Path, g.Nodes[e.Target].Path, what, s.File, s.Line, s.Code)));
				}
				break;
		}
		var distinct = items.DistinctBy(i => (i.From, i.To, i.What, i.File, i.Line))
			.OrderBy(i => i.From, StringComparer.Ordinal).ThenBy(i => i.To, StringComparer.Ordinal).ThenBy(i => i.File).ThenBy(i => i.Line)
			.ToList();
		return new LinkDetail {
			From = from.Path,
			To = to.Path,
			Kind = kind,
			Meaning = meaning,
			Total = distinct.Count,
			Items = distinct.Take(MaxItems).ToList(),
		};
	}

	static string Describe(MemberUse u) => u.Member switch {
		"" => $"uses the type {u.Target.Name}",
		".ctor" => $"creates {u.Target.Name} (new)",
		".state" => $"reads or sets properties of {u.Target.Name}",
		_ => $"calls {u.Target.Name}.{u.Member}()",
	};
}
