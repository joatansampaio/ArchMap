namespace ArchMap;

using System.Diagnostics;

/// Ways to run (the solution comes from --repo, ARCH_MAP_REPO, the saved config, or the current folder):
///   pnpm serve [--repo ~/src/App]                           serve the page on :8765; asks for the solution the first time
///   pnpm map   [--repo ~/src/App]                           scan, write <data>/out/ (page, graph, report)
///   pnpm map --problems                                     print the problem list; exit 2 when one is high
///   pnpm map --analyze core/X [--rules rules/x.yaml]        print one analysis; exit 2 when a rule fails
public static class Program {
	public static int Main(string[] args) {
		// The tool's code (viewer, node_modules) sits next to ArchMap.csproj. What you make with it
		// (config.json, rules/, out/) lives in a data folder outside every repository.
		var toolDir = ToolDir();
		var dataDir = DataDir(args);
		var root = RepoRoot(args, dataDir, out var badRepo);
		if (badRepo != null) {
			Console.Error.WriteLine($"{badRepo} has no .sln or .slnx file, so ArchMap cannot scan it.");
			return 1;
		}
		var serve = args.Contains("serve");
		if (root == null && !serve) {
			Console.Error.WriteLine("ArchMap does not know which solution to scan. Run `pnpm serve` and choose it, or pass --repo <solution folder> once: the tool remembers it.");
			return 1;
		}
		var outIndex = Array.IndexOf(args, "--out");
		var outDir = outIndex >= 0 && outIndex + 1 < args.Length ? Path.GetFullPath(args[outIndex + 1]) : Path.Combine(dataDir, "out");
		if (!File.Exists(Path.Combine(toolDir, "node_modules", "d3", "dist", "d3.min.js"))) {
			Console.Error.WriteLine($"d3 is missing: run `pnpm install` in {toolDir} first.");
			return 1;
		}

		var port = 8765;
		var portIndex = Array.IndexOf(args, "--port");
		if (portIndex >= 0 && portIndex + 1 < args.Length) {
			port = int.Parse(args[portIndex + 1]);
		}
		if (root == null) {
			Server.Run(null, toolDir, dataDir, outDir, port);
			return 0;
		}

		var workspace = Workspace.Scan(root, toolDir, dataDir, outDir);

		if (args.Contains("--problems")) {
			var problems = Problems.Find(workspace.Analyzer);
			File.WriteAllText(Path.Combine(outDir, "problems.json"), Server.ToJson(problems));
			Console.WriteLine(Problems.ToText(problems));
			return problems.Problems.Any(p => p.Severity == "high") ? 2 : 0;
		}
		var analyzeIndex = Array.IndexOf(args, "--analyze");
		if (analyzeIndex >= 0) {
			var rulesIndex = Array.IndexOf(args, "--rules");
			var rules = rulesIndex >= 0 ? RuleSet.Parse(File.ReadAllText(args[rulesIndex + 1])) : null;
			var scope = analyzeIndex + 1 < args.Length && !args[analyzeIndex + 1].StartsWith("--") ? args[analyzeIndex + 1].Split(',').ToList() : rules?.Scope ?? [];
			var analysis = workspace.Analyzer.Run(scope, rules);
			File.WriteAllText(Path.Combine(outDir, "analysis.json"), Server.ToJson(analysis));
			Console.WriteLine(Server.ToText(analysis));
			return analysis.Rules.Any(r => !r.Passed) ? 2 : 0;
		}
		if (serve) {
			Server.Run(workspace, toolDir, dataDir, outDir, port);
		}
		return 0;
	}

	/// --repo (saved for next time), then ARCH_MAP_REPO, then the saved config, then the first folder
	/// holding a solution, from the current one up. badRepo names a given folder with no solution.
	static string? RepoRoot(string[] args, string dataDir, out string? badRepo) {
		badRepo = null;
		var index = Array.IndexOf(args, "--repo");
		if (index >= 0 && index + 1 < args.Length) {
			var full = Config.Expand(args[index + 1]);
			if (!Config.IsSolution(full)) {
				badRepo = full;
				return null;
			}
			Config.SaveRepo(dataDir, full);
			return full;
		}
		var fromEnv = Environment.GetEnvironmentVariable("ARCH_MAP_REPO");
		if (!string.IsNullOrEmpty(fromEnv)) {
			var full = Config.Expand(fromEnv);
			badRepo = Config.IsSolution(full) ? null : full;
			return badRepo == null ? full : null;
		}
		if (Config.SavedRepo(dataDir) is { } saved) {
			return saved;
		}
		for (var dir = new DirectoryInfo(Directory.GetCurrentDirectory()); dir != null; dir = dir.Parent) {
			if (Config.IsSolution(dir.FullName)) {
				return dir.FullName;
			}
		}
		return null;
	}

	/// --data, then ARCH_MAP_DATA, then $XDG_DATA_HOME/arch-map, then ~/.local/share/arch-map.
	public static string DataDir(string[] args) {
		var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		var index = Array.IndexOf(args, "--data");
		var given = index >= 0 && index + 1 < args.Length ? args[index + 1] : Environment.GetEnvironmentVariable("ARCH_MAP_DATA");
		var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
		var dir = !string.IsNullOrEmpty(given) ? given.Replace("~", home)
			: Path.Combine(!string.IsNullOrEmpty(xdg) ? xdg : Path.Combine(home, ".local", "share"), "arch-map");
		dir = Path.GetFullPath(dir);
		Directory.CreateDirectory(dir);
		return dir;
	}

	/// The folder holding ArchMap.csproj, found from the built program's location (bin/...).
	static string ToolDir() {
		for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent) {
			if (File.Exists(Path.Combine(dir.FullName, "ArchMap.csproj"))) {
				return dir.FullName;
			}
		}
		return Directory.GetCurrentDirectory();
	}
}

/// One scan of a solution and everything built from it.
public class Workspace {
	/// The folder or solution file the user chose; Profile.Root is the solution's folder.
	public string Root { get; init; } = "";
	public Profile Profile { get; init; } = null!;
	public string ToolDir { get; init; } = "";
	public string DataDir { get; init; } = "";
	public string OutDir { get; init; } = "";
	public string Commit { get; init; } = "";
	public Graph Graph { get; init; } = null!;
	public Analyzer Analyzer { get; init; } = null!;
	/// The scan data the page carries, kept so the page can be built again without a scan.
	public string GraphJson { get; init; } = "";

	/// The map page: the viewer files read from disk now, with this scan's data. The server
	/// builds it on every request, so a browser refresh shows viewer changes without a Rescan.
	public string Page() => BuildPage(ToolDir, Profile.Name, GraphJson);

	static string BuildPage(string toolDir, string name, string graphJson) {
		var viewer = Path.Combine(toolDir, "viewer");
		return File.ReadAllText(Path.Combine(viewer, "index.html"))
			.Replace("__NAME__", System.Net.WebUtility.HtmlEncode(name))
			.Replace("/*__CSS__*/", File.ReadAllText(Path.Combine(viewer, "viewer.css")))
			.Replace("/*__D3__*/", File.ReadAllText(Path.Combine(toolDir, "node_modules", "d3", "dist", "d3.min.js")))
			.Replace("/*__GRAPH__*/", "window.ARCH_GRAPH = " + graphJson + ";")
			.Replace("/*__JS__*/", File.ReadAllText(Path.Combine(viewer, "viewer.js")));
	}

	public string RulesDir => Path.Combine(DataDir, "rules");

	public static Workspace Scan(string root, string toolDir, string dataDir, string outDir) {
		var clock = Stopwatch.StartNew();
		var profile = Profile.Load(root, dataDir, out var error) ?? throw new InvalidOperationException(error);
		Profile.Current = profile;
		var graph = new Graph(profile.Name, profile.Projects.Select(p => (p.Prefix, p.Name)));
		Console.WriteLine($"Scanning {profile.Solution}{(profile.ProfilePath != null ? $" with profile {profile.ProfilePath}" : "")}");
		var cs = new CSharpScan(profile, graph);
		cs.Run();
		Console.WriteLine($"  C# done after {clock.Elapsed.TotalSeconds:0.0}s");

		var commit = Git(profile.Root, "rev-parse --short HEAD").Trim();
		if (commit == "") {
			commit = "no git";
		}
		var report = new Report(graph);
		report.Run();

		Directory.CreateDirectory(outDir);
		File.WriteAllText(Path.Combine(outDir, "graph.json"), graph.ToJson(commit, withEvidence: true));
		File.WriteAllText(Path.Combine(outDir, "arch-report.json"), report.ToJson(commit));
		File.WriteAllText(Path.Combine(outDir, "arch-report.md"), report.ToMarkdown(commit));
		var graphJson = graph.ToJson(commit, withEvidence: false);
		var page = BuildPage(toolDir, profile.Name, graphJson);
		var htmlPath = Path.Combine(outDir, "arch-map.html");
		File.WriteAllText(htmlPath, page);

		var kinds = graph.Edges.GroupBy(e => e.Kind).Select(g => $"{g.Key} {g.Count()}");
		Console.WriteLine($"{graph.Nodes.Count} nodes; edges: {string.Join(", ", kinds)}; {report.Candidates.Count} report candidates");
		Console.WriteLine($"Data folder: {dataDir}");
		Console.WriteLine($"Wrote {htmlPath} in {clock.Elapsed.TotalSeconds:0.0}s");
		return new Workspace {
			Root = root,
			Profile = profile,
			ToolDir = toolDir,
			DataDir = dataDir,
			OutDir = outDir,
			Commit = commit,
			Graph = graph,
			Analyzer = new Analyzer(graph, cs, commit),
			GraphJson = graphJson,
		};
	}

	public static string Git(string root, string arguments) {
		var start = new ProcessStartInfo("git", $"-C \"{root}\" {arguments}") { RedirectStandardOutput = true, UseShellExecute = false };
		using var process = Process.Start(start)!;
		var output = process.StandardOutput.ReadToEnd();
		process.WaitForExit();
		return output;
	}
}
