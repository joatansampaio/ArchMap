namespace ArchMap;

public static class GraphAlgorithms {
	/// Tarjan: groups of nodes that all reach each other.
	public static List<List<Node>> StronglyConnected(Dictionary<Node, List<Node>> adjacency) {
		var index = 0;
		var stack = new Stack<Node>();
		var onStack = new HashSet<Node>();
		var indices = new Dictionary<Node, int>();
		var low = new Dictionary<Node, int>();
		var result = new List<List<Node>>();
		var nodes = adjacency.Keys.Concat(adjacency.Values.SelectMany(v => v)).Distinct().ToList();

		void Visit(Node v) {
			indices[v] = low[v] = index++;
			stack.Push(v);
			onStack.Add(v);
			foreach (var w in adjacency.GetValueOrDefault(v) ?? new()) {
				if (!indices.ContainsKey(w)) {
					Visit(w);
					low[v] = Math.Min(low[v], low[w]);
				} else if (onStack.Contains(w)) {
					low[v] = Math.Min(low[v], indices[w]);
				}
			}
			if (low[v] == indices[v]) {
				var component = new List<Node>();
				Node w;
				do {
					w = stack.Pop();
					onStack.Remove(w);
					component.Add(w);
				} while (w != v);
				result.Add(component);
			}
		}

		foreach (var node in nodes.Where(n => !indices.ContainsKey(n))) {
			Visit(node);
		}
		return result;
	}
}
