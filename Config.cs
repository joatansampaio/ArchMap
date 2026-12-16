namespace ArchMap;

using System.Text.Json;
using System.Text.Json.Nodes;

/// Remembers the solution to scan in <data folder>/config.json, so you choose it once.
public static class Config {
	static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

	static string FilePath(string dataDir) => Path.Combine(dataDir, "config.json");

	/// The full path, with a leading ~ expanded.
	public static string Expand(string path) {
		var trimmed = path.Trim();
		if (trimmed == "~" || trimmed.StartsWith("~/")) {
			trimmed = Home + trimmed[1..];
		}
		return Path.GetFullPath(trimmed);
	}

	/// True for a .sln or .slnx file, or a folder that holds one.
	public static bool IsSolution(string? path) => !string.IsNullOrEmpty(path) && Profile.FindSolution(path) != null;

	public static string? SavedRepo(string dataDir) {
		var file = FilePath(dataDir);
		if (!File.Exists(file)) {
			return null;
		}
		try {
			var repo = JsonNode.Parse(File.ReadAllText(file))?["repo"]?.GetValue<string>();
			return IsSolution(repo) ? repo : null;
		} catch (Exception) {
			return null;
		}
	}

	public static void SaveRepo(string dataDir, string repo) {
		var json = new JsonObject { ["repo"] = repo };
		File.WriteAllText(FilePath(dataDir), json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).Replace("  ", "\t") + "\n");
	}

	/// Solution folders near home, for the first-run screen: home itself and three levels below it.
	public static List<string> Candidates() {
		var found = new List<string>();
		void Look(string dir, int depth) {
			if (found.Count >= 20) {
				return;
			}
			if (IsSolution(dir)) {
				found.Add(dir);
				return;
			}
			if (depth == 0) {
				return;
			}
			IEnumerable<string> children;
			try {
				children = Directory.EnumerateDirectories(dir).Where(d => !Path.GetFileName(d).StartsWith('.') && Path.GetFileName(d) != "node_modules").ToList();
			} catch (Exception) {
				return;
			}
			foreach (var child in children) {
				Look(child, depth - 1);
			}
		}
		Look(Home, 3);
		return found;
	}
}
