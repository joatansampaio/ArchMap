namespace ArchMap;

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

/// One C# project the scan reads. Prefix is the first part of every map path inside it.
public record SourceProject(string Name, string Dir, string Prefix);

/// What the scan reads and how the checks see it. Any C# solution gets the general profile, built
/// from its .sln or .slnx. A profile file in <data folder>/profiles/ can replace it for one solution:
/// short prefixes, only some projects, schema folders, test setup that lives in the code.
public class Profile {
	/// The profile of the last scan. The checks read it; the tool scans one solution at a time.
	public static Profile Current { get; set; } = null!;

	/// Shown as the root of the map and in page titles.
	public string Name { get; init; } = "";
	public string Root { get; init; } = "";
	public string? Solution { get; init; }
	/// The profile file this came from, or null for the general profile.
	public string? ProfilePath { get; init; }
	/// One line on what the code is, for the AI pass. Null: the project list.
	public string? Description { get; init; }
	/// Group tables under the module whose own .sql script creates them (Orders.sql), not under their main writer.
	public bool TablesByScript { get; init; }
	public List<SourceProject> Projects { get; init; } = new();
	/// Test projects the scan leaves out, by name.
	public List<string> SkippedTests { get; init; } = new();
	/// Analyzers, source generators and other Roslyn components: they run in the build, not in the app.
	public List<string> SkippedAnalyzers { get; init; } = new();
	/// The projects whose modules the problem checks look at (the domain); the others only use them.
	public string[] Main { get; init; } = [];
	/// The API project, whose direct table writes the report flags. Null when there is none.
	public string? ApiPrefix { get; init; }
	/// Test setup that lives in the code and touches every module on purpose; not a real user.
	public string[] TestSupport { get; init; } = [];
	/// Modules that write every table on purpose (schema upgrades).
	public string[] SchemaWriters { get; init; } = [];
	/// Folders whose .sql (and .cs) files create the tables, relative to Root. Empty: every .sql file in Root.
	public string[] SchemaDirs { get; init; } = [];

	public bool IsCode(string path) => Projects.Any(p => path.StartsWith(p.Prefix + "/"));

	public bool IsMain(string path) => Main.Any(m => path.StartsWith(m + "/"));

	public string Describe() => Description ?? $"{Name} (C#: projects {string.Join(", ", Projects.Select(p => p.Name))})";

	static readonly string[] SkipDirs = ["bin", "obj", "node_modules", ".git", ".vs", ".idea"];

	/// Every file with this extension under a folder, without build output and tool folders.
	public static IEnumerable<string> FilesUnder(string dir, string pattern) {
		var stack = new Stack<string>([dir]);
		while (stack.Count > 0) {
			var current = stack.Pop();
			IEnumerable<string> files;
			IEnumerable<string> dirs;
			try {
				files = Directory.EnumerateFiles(current, pattern).ToList();
				dirs = Directory.EnumerateDirectories(current).Where(d => !SkipDirs.Contains(Path.GetFileName(d))).ToList();
			} catch (Exception) {
				continue;
			}
			foreach (var file in files) {
				yield return file;
			}
			foreach (var sub in dirs.OrderDescending(StringComparer.Ordinal)) {
				stack.Push(sub);
			}
		}
	}

	/// The solution file in a folder (or the file itself), or null. With several, the one named
	/// like the folder wins, then the one with most projects.
	public static string? FindSolution(string path) {
		if (File.Exists(path) && (path.EndsWith(".sln") || path.EndsWith(".slnx"))) {
			return path;
		}
		if (!Directory.Exists(path)) {
			return null;
		}
		var all = Directory.EnumerateFiles(path).Where(f => f.EndsWith(".sln") || f.EndsWith(".slnx")).Order(StringComparer.Ordinal).ToList();
		if (all.Count <= 1) {
			return all.FirstOrDefault();
		}
		var folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
		return all.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals(folder, StringComparison.OrdinalIgnoreCase))
			?? all.OrderByDescending(f => ProjectPaths(f).Count).First();
	}

	static readonly Regex SlnProject = new(@"^Project\(""\{[^}]+\}""\)\s*=\s*""([^""]+)"",\s*""([^""]+\.csproj)""", RegexOptions.Multiline);

	/// The .csproj files a solution names, as full paths.
	public static List<string> ProjectPaths(string solution) {
		var dir = Path.GetDirectoryName(solution)!;
		var text = File.ReadAllText(solution);
		IEnumerable<string> relative = solution.EndsWith(".slnx")
			? XDocument.Parse(text).Descendants("Project").Select(p => (string?)p.Attribute("Path")).OfType<string>()
			: SlnProject.Matches(text).Select(m => m.Groups[2].Value);
		return relative
			.Where(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
			.Select(p => Path.GetFullPath(Path.Combine(dir, p.Replace('\\', Path.DirectorySeparatorChar))))
			.Where(File.Exists)
			.Distinct()
			.ToList();
	}

	static bool IsTestProject(string csproj) {
		var name = Path.GetFileNameWithoutExtension(csproj);
		if (Regex.IsMatch(name, @"(^|[.\-_])(Tests?|Specs?|UnitTests?|IntegrationTests?)$", RegexOptions.IgnoreCase) || name.EndsWith("-test", StringComparison.OrdinalIgnoreCase)) {
			return true;
		}
		var text = File.ReadAllText(csproj);
		return Regex.IsMatch(text, @"<IsTestProject>\s*true", RegexOptions.IgnoreCase)
			|| Regex.IsMatch(text, @"Include=""(Microsoft\.NET\.Test\.Sdk|NUnit|xunit|xunit\.v3|MSTest\.TestFramework|MSTest)""", RegexOptions.IgnoreCase);
	}

	/// A Roslyn component: it says so (IsRoslynComponent), or another project of the solution loads it
	/// as an analyzer (OutputItemType="Analyzer").
	static HashSet<string> AnalyzerProjects(List<string> csprojs) {
		var found = new HashSet<string>(StringComparer.Ordinal);
		foreach (var csproj in csprojs) {
			var text = File.ReadAllText(csproj);
			if (Regex.IsMatch(text, @"<IsRoslynComponent>\s*true", RegexOptions.IgnoreCase)) {
				found.Add(Path.GetFullPath(csproj));
			}
			foreach (Match m in Regex.Matches(text, @"<ProjectReference\b[^>]*>", RegexOptions.IgnoreCase)) {
				var include = Regex.Match(m.Value, @"Include=""([^""]+)""", RegexOptions.IgnoreCase);
				if (include.Success && Regex.IsMatch(m.Value, @"OutputItemType=""Analyzer""", RegexOptions.IgnoreCase)) {
					found.Add(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(csproj)!, include.Groups[1].Value.Replace('\\', '/'))));
				}
			}
		}
		return found;
	}

	/// The profile for a folder or solution file, or null with the reason. A profile file in
	/// <data folder>/profiles/ whose "solution" names this solution file wins over the general one.
	public static Profile? Load(string path, string dataDir, out string? error) {
		error = null;
		var solution = FindSolution(path);
		if (solution == null) {
			error = $"{path} has no .sln or .slnx file. Choose the folder that holds the solution.";
			return null;
		}
		var root = Path.GetDirectoryName(solution)!;
		var custom = FromFile(root, solution, dataDir, out error);
		if (custom != null || error != null) {
			return custom;
		}

		var projects = new List<SourceProject>();
		var tests = new List<string>();
		var analyzers = new List<string>();
		var paths = ProjectPaths(solution).ToList();
		var analyzerPaths = AnalyzerProjects(paths);
		foreach (var csproj in paths) {
			var name = Path.GetFileNameWithoutExtension(csproj);
			if (IsTestProject(csproj)) {
				tests.Add(name);
				continue;
			}
			if (analyzerPaths.Contains(Path.GetFullPath(csproj))) {
				analyzers.Add(name);
				continue;
			}
			var prefix = name;
			for (var i = 2; projects.Any(p => p.Prefix == prefix) || prefix == "db"; i++) {
				prefix = $"{name}-{i}";
			}
			projects.Add(new SourceProject(name, Path.GetDirectoryName(csproj)!, prefix));
		}
		if (projects.Count == 0) {
			error = $"{Path.GetFileName(solution)} has no C# projects to scan{(tests.Count > 0 ? " (only test projects)" : "")}.";
			return null;
		}
		// Projects nested in another project's folder would be read twice: the inner one wins its files.
		var api = projects.FirstOrDefault(p => File.ReadAllText(Path.Combine(p.Dir, p.Name + ".csproj")).Contains("Microsoft.NET.Sdk.Web"));
		var main = projects.Where(p => p != api || projects.Count == 1).Select(p => p.Prefix).ToArray();
		return new Profile {
			Name = Path.GetFileNameWithoutExtension(solution),
			Root = root,
			Solution = solution,
			Projects = projects,
			SkippedTests = tests,
			SkippedAnalyzers = analyzers,
			Main = main,
			ApiPrefix = projects.Count > 1 ? api?.Prefix : null,
		};
	}

	/// A profile file: JSON in <data folder>/profiles/, for one solution file name. Every field but
	/// "solution" and "projects" is optional. Paths in "projects[].dir" and "schemaDirs" are relative
	/// to the solution folder. See README.md, "Profiles".
	sealed record ProfileFile(
		string Solution,
		string? Name,
		string? Description,
		List<ProfileFileProject> Projects,
		string[]? Main,
		string? Api,
		string[]? TestSupport,
		string[]? SchemaWriters,
		string[]? SchemaDirs,
		bool TablesByScript,
		string[]? SkippedTests);

	sealed record ProfileFileProject(string Name, string? Dir, string? Prefix);

	static readonly JsonSerializerOptions FileJson = new() {
		PropertyNameCaseInsensitive = true,
		ReadCommentHandling = JsonCommentHandling.Skip,
		AllowTrailingCommas = true,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
	};

	static Profile? FromFile(string root, string solution, string dataDir, out string? error) {
		error = null;
		var dir = Path.Combine(dataDir, "profiles");
		if (!Directory.Exists(dir)) {
			return null;
		}
		foreach (var file in Directory.EnumerateFiles(dir, "*.json").Order(StringComparer.Ordinal)) {
			ProfileFile? p;
			try {
				p = JsonSerializer.Deserialize<ProfileFile>(File.ReadAllText(file), FileJson);
			} catch (JsonException e) {
				error = $"{file} is not a valid profile: {e.Message}";
				return null;
			}
			if (p == null || !Path.GetFileName(solution).Equals(p.Solution, StringComparison.OrdinalIgnoreCase)) {
				continue;
			}
			var projects = (p.Projects ?? []).Select(x => new SourceProject(x.Name, Path.GetFullPath(Path.Combine(root, x.Dir ?? x.Name)), x.Prefix ?? x.Name)).ToList();
			var missing = projects.FirstOrDefault(x => !Directory.Exists(x.Dir));
			if (projects.Count == 0 || missing != null) {
				error = $"{file}: {(missing != null ? $"the folder {missing.Dir} does not exist" : "it names no projects")}.";
				return null;
			}
			return new Profile {
				Name = p.Name ?? Path.GetFileNameWithoutExtension(solution),
				Root = root,
				Solution = solution,
				ProfilePath = file,
				Description = p.Description,
				Projects = projects,
				SkippedTests = [.. p.SkippedTests ?? []],
				Main = p.Main ?? [.. projects.Select(x => x.Prefix)],
				ApiPrefix = p.Api,
				TestSupport = p.TestSupport ?? [],
				SchemaWriters = p.SchemaWriters ?? [],
				SchemaDirs = p.SchemaDirs ?? [],
				TablesByScript = p.TablesByScript,
			};
		}
		return null;
	}
}
