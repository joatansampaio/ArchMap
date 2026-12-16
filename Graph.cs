namespace ArchMap;

using System.Text.Json;
using System.Text.Json.Serialization;

/// One bubble on the map: a folder, a C# type, a web file or a database table.
public class Node {
	public int Id { get; init; }
	public int Parent { get; init; } = -1;
	public string Path { get; init; } = "";
	public string Name { get; init; } = "";
	public string Kind { get; set; } = "group";
	public int Loc { get; set; }
	public string? File { get; set; }
	public string? Detail { get; set; }
	public bool Abstract { get; set; }
	/// For an AI-contracted module's bubbles: module, contract or aiimpl.
	public string? Zone { get; set; }

	/// The module a node belongs to: its first two path segments, a project and a folder, such as Shop.Domain/Orders.
	public string Module {
		get {
			var parts = Path.Split('/');
			return parts.Length >= 2 ? parts[0] + "/" + parts[1] : Path;
		}
	}
}

/// Where a link shows up in the code: a repo-relative file, a 1-based line and that line's text.
public record Evidence(string File, int Line, string Code) {
	public override string ToString() => $"{File}:{Line}";
}

public class Edge {
	public int Source { get; init; }
	public int Target { get; init; }
	public string Kind { get; init; } = "";
	public int Count { get; set; }
	public SortedSet<string> Via { get; } = new(StringComparer.Ordinal);
	public List<Evidence> Samples { get; } = new();
}

/// The whole map: a tree of nodes and the edges between leaves.
public class Graph {
	public const int MaxVia = 12;
	public const int MaxSamples = 3;

	readonly Dictionary<string, Node> _byPath = new(StringComparer.Ordinal);
	readonly Dictionary<(int, int, string), Edge> _edges = new();

	public List<Node> Nodes { get; } = new();
	/// The top-level folders of the map that hold code, in order, with the project each one is.
	public List<(string Prefix, string Label)> Projects { get; }
	public IEnumerable<Edge> Edges => _edges.Values;
	/// Uses that an AI-contracted module forbids. The page draws them as rule lines.
	public List<ContractBreak> Breaks { get; } = new();

	public Graph(string name, IEnumerable<(string Prefix, string Label)> projects) {
		Projects = projects.ToList();
		var root = new Node { Id = 0, Path = "", Name = name };
		Nodes.Add(root);
		_byPath[""] = root;
	}

	public Node? Find(string path) => _byPath.GetValueOrDefault(path);

	/// Returns the folder node at a path, creating it and any missing parents.
	public Node Group(string path) {
		if (_byPath.TryGetValue(path, out var existing)) {
			return existing;
		}
		var slash = path.LastIndexOf('/');
		var parent = slash < 0 ? Nodes[0] : Group(path[..slash]);
		var node = new Node { Id = Nodes.Count, Parent = parent.Id, Path = path, Name = path[(slash + 1)..] };
		Nodes.Add(node);
		_byPath[path] = node;
		return node;
	}

	/// Adds a leaf node. A second leaf with the same path gets a numbered suffix.
	public Node Leaf(string path, string kind) {
		var unique = path;
		for (var i = 2; _byPath.ContainsKey(unique); i++) {
			unique = $"{path}~{i}";
		}
		var slash = unique.LastIndexOf('/');
		var parent = Group(unique[..slash]);
		var node = new Node { Id = Nodes.Count, Parent = parent.Id, Path = unique, Name = unique[(slash + 1)..], Kind = kind };
		Nodes.Add(node);
		_byPath[unique] = node;
		return node;
	}

	public void AddEdge(Node source, Node target, string kind, int count = 1, string? via = null, IEnumerable<Evidence>? samples = null) {
		if (source.Id == target.Id) {
			return;
		}
		var key = (source.Id, target.Id, kind);
		if (!_edges.TryGetValue(key, out var edge)) {
			edge = new Edge { Source = source.Id, Target = target.Id, Kind = kind };
			_edges[key] = edge;
		}
		edge.Count += count;
		if (via != null && edge.Via.Count < MaxVia) {
			edge.Via.Add(via);
		}
		foreach (var sample in samples ?? []) {
			if (edge.Samples.Count >= MaxSamples) {
				break;
			}
			if (!edge.Samples.Contains(sample)) {
				edge.Samples.Add(sample);
			}
		}
	}

	/// The graph as JSON. The page leaves the evidence out to stay small; graph.json keeps it for agents.
	public string ToJson(string commit, bool withEvidence) {
		var payload = new {
			generatedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm 'UTC'"),
			commit,
			name = Nodes[0].Name,
			projects = Projects.Select(p => new { prefix = p.Prefix, label = p.Label }),
			nodes = Nodes.Select(n => new {
				id = n.Id,
				parent = n.Parent,
				name = n.Name,
				path = n.Path,
				kind = n.Kind,
				loc = n.Loc,
				file = n.File,
				detail = n.Detail,
				@abstract = n.Abstract ? true : (bool?)null,
				zone = n.Zone,
			}),
			edges = _edges.Values.OrderBy(e => e.Source).ThenBy(e => e.Target).Select(e => new {
				s = e.Source,
				t = e.Target,
				k = e.Kind,
				n = e.Count,
				via = e.Via.Count == 0 ? null : e.Via.ToArray(),
				at = withEvidence && e.Samples.Count > 0 ? e.Samples.Select(s => new { file = s.File, line = s.Line, code = s.Code }) : null,
			}),
			breaks = Breaks.Count == 0 ? null : Breaks.Select(b => new { s = b.From, t = b.To, rule = b.Rule }),
		};
		return JsonSerializer.Serialize(payload, new JsonSerializerOptions {
			PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
			DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		});
	}
}
