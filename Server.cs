namespace ArchMap;

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

public record AnalyzeRequest(List<string>? Scope, string? Rules);
public record RepoRequest(string Path);


/// The page and its API on localhost. Everything runs on the scan held in memory,
/// so a Run takes well under a second; Rescan picks up code changes.
public static class Server {
	static readonly JsonSerializerOptions Json = new() {
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	static readonly Regex RuleName = new("^[a-z0-9][a-z0-9-]{0,60}$");

	public static string ToJson(object value) => JsonSerializer.Serialize(value, Json);

	public static void Run(Workspace? first, string toolDir, string dataDir, string outDir, int port) {
		// Null until the solution is known: then the page asks for it, and every other call waits.
		Workspace current = first!;
		var scanning = new SemaphoreSlim(1, 1);
		var builder = WebApplication.CreateBuilder();
		builder.Logging.SetMinimumLevel(LogLevel.Warning);
		builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
		builder.Services.ConfigureHttpJsonOptions(o => {
			o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
			o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
		});
		var app = builder.Build();

		app.Use(async (context, next) => {
			var path = context.Request.Path.Value ?? "";
			if (current == null && path.StartsWith("/api/") && path != "/api/repo") {
				context.Response.StatusCode = StatusCodes.Status409Conflict;
				await context.Response.WriteAsJsonAsync(new { error = "Choose the solution first." });
				return;
			}
			await next();
		});

		app.MapGet("/", () => current == null
			? Results.Content(File.ReadAllText(Path.Combine(toolDir, "viewer", "setup.html")), "text/html")
			: Results.Content(current.Page().Replace("/*__SERVER__*/", "window.ARCH_SERVER = true;"), "text/html"));

		app.MapGet("/api/repo", () => Results.Ok(new { repo = current?.Root, candidates = current == null ? Config.Candidates() : [] }));

		// Choose or change the solution: check it, remember it, scan it.
		app.MapPost("/api/repo", async (RepoRequest request) => {
			var full = Config.Expand(request.Path ?? "");
			if (Profile.Load(full, dataDir, out var error) == null) {
				return Results.BadRequest(new { error });
			}
			if (!await scanning.WaitAsync(0)) {
				return Results.Conflict(new { error = "A scan is already running." });
			}
			try {
				Config.SaveRepo(dataDir, full);
				current = await Task.Run(() => Workspace.Scan(full, toolDir, dataDir, outDir));
				return Results.Ok(new { repo = full, commit = current.Commit });
			} finally {
				scanning.Release();
			}
		});

		app.MapPost("/api/analyze", (AnalyzeRequest request) => {
			var rules = string.IsNullOrWhiteSpace(request.Rules) ? null : RuleSet.Parse(request.Rules);
			var scope = request.Scope is { Count: > 0 } s ? s : rules?.Scope ?? [];
			if (scope.Count == 0) {
				return Results.BadRequest(new { error = "Pick a scope: select a bubble and press Add, or write `scope:` in the rules." });
			}
			return Results.Text(ToJson(current.Analyzer.Run(scope, rules)), "application/json");
		});

		app.MapGet("/api/link", (int from, int to, string kind) => from >= 0 && to >= 0 && from < current.Graph.Nodes.Count && to < current.Graph.Nodes.Count
			? Results.Text(ToJson(LinkDetails.Find(current.Analyzer, from, to, kind)), "application/json")
			: Results.BadRequest(new { error = "Unknown node." }));

		app.MapGet("/api/problems", () => Results.Text(ToJson(Problems.Find(current.Analyzer)), "application/json"));

		app.MapGet("/api/rules", () => Directory.Exists(current.RulesDir)
			? Directory.EnumerateFiles(current.RulesDir, "*.yaml").Select(Path.GetFileNameWithoutExtension).Order().ToList()
			: new List<string?>());
		app.MapGet("/api/rules/{name}", (string name) => RuleName.IsMatch(name) && File.Exists(RulePath(current, name))
			? Results.Text(File.ReadAllText(RulePath(current, name)))
			: Results.NotFound());
		app.MapPut("/api/rules/{name}", async (string name, HttpRequest http) => {
			if (!RuleName.IsMatch(name)) {
				return Results.BadRequest(new { error = "Use lower-case letters, digits and dashes for a rules name." });
			}
			var text = await new StreamReader(http.Body).ReadToEndAsync();
			var parsed = RuleSet.Parse(text);
			if (parsed.Errors.Count > 0) {
				return Results.BadRequest(new { error = string.Join(" ", parsed.Errors) });
			}
			Directory.CreateDirectory(current.RulesDir);
			await File.WriteAllTextAsync(RulePath(current, name), text);
			return Results.Ok(new { saved = name });
		});

		app.MapPost("/api/ai", async (AnalyzeRequest request) => {
			var rules = string.IsNullOrWhiteSpace(request.Rules) ? null : RuleSet.Parse(request.Rules);
			var scope = request.Scope is { Count: > 0 } s ? s : rules?.Scope ?? [];
			var analysis = current.Analyzer.Run(scope, rules);
			return Results.Text(await AiReview(current, analysis), "application/json");
		});

		app.MapPost("/api/rescan", async () => {
			if (!await scanning.WaitAsync(0)) {
				return Results.Conflict(new { error = "A rescan is already running." });
			}
			try {
				current = await Task.Run(() => Workspace.Scan(current.Root, toolDir, dataDir, outDir));
				return Results.Ok(new { commit = current.Commit });
			} finally {
				scanning.Release();
			}
		});

		Console.WriteLine($"ArchMap is serving http://127.0.0.1:{port}/ (Ctrl+C to stop){(current == null ? ": open it to choose the solution" : "")}");
		app.Run();
	}

	static string RulePath(Workspace w, string name) => Path.Combine(w.RulesDir, name + ".yaml");

	// ---- AI pass -------------------------------------------------------------

	/// Settings and environment that let Claude Code bill an API account. The AI pass drops all of
	/// them, so only a Claude subscription login (claude.ai) can run it.
	static readonly string[] ApiAccountVariables = [
		"ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "ANTHROPIC_CUSTOM_HEADERS",
		"CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY", "AWS_BEARER_TOKEN_BEDROCK",
	];
	// Hooks off so user hooks cannot rewrite the answer; no key helper so a settings file cannot add a key.
	const string NoApiKeySettings = """{"disableAllHooks":true,"apiKeyHelper":""}""";

	static ProcessStartInfo ClaudeStart(string root) {
		var start = new ProcessStartInfo("claude") {
			WorkingDirectory = root,
			RedirectStandardInput = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
		};
		foreach (var name in ApiAccountVariables) {
			start.Environment.Remove(name);
		}
		return start;
	}

	/// Null when Claude Code is logged in with a Claude subscription; otherwise why the AI pass will not run.
	static async Task<string?> SubscriptionRefusal(string root) {
		var start = ClaudeStart(root);
		foreach (var arg in new[] { "auth", "status" }) {
			start.ArgumentList.Add(arg);
		}
		const string Login = "Run `claude`, then /login with your Claude subscription.";
		try {
			using var process = Process.Start(start)!;
			process.StandardInput.Close();
			var text = await process.StandardOutput.ReadToEndAsync();
			await process.WaitForExitAsync();
			var status = JsonNode.Parse(text);
			if (status?["loggedIn"]?.GetValue<bool>() != true) {
				return $"Claude Code is not logged in. {Login}";
			}
			var method = status["authMethod"]?.GetValue<string>();
			var provider = status["apiProvider"]?.GetValue<string>();
			return method == "claude.ai" && provider == "firstParty"
				? null
				: $"Ask AI works only with a Claude subscription, and Claude Code uses {method ?? "an unknown login"} ({provider}). {Login}";
		} catch (Exception e) {
			return $"Could not check the Claude Code login (`claude auth status`): {e.Message}";
		}
	}

	/// Asks Claude Code, read-only, to judge the static findings and check the `ai:` rules,
	/// citing code for every verdict. Cached by prompt, so an unchanged run costs nothing.
	static async Task<string> AiReview(Workspace w, AnalysisResult a) {
		var prompt = AiPrompt(a);
		var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prompt)))[..16];
		var cacheDir = Path.Combine(w.OutDir, "ai-cache");
		var cacheFile = Path.Combine(cacheDir, hash + ".json");
		if (File.Exists(cacheFile)) {
			return await File.ReadAllTextAsync(cacheFile);
		}
		var refusal = await SubscriptionRefusal(w.Profile.Root);
		if (refusal != null) {
			return ToJson(new { error = refusal });
		}
		var start = ClaudeStart(w.Profile.Root);
		// Read-only (plan mode, only Read/Grep/Glob), hooks off so user hooks cannot rewrite the answer,
		// and a JSON schema so the answer comes back as data.
		foreach (var arg in new[] {
			"-p", "--output-format", "json", "--permission-mode", "plan", "--allowedTools", "Read,Grep,Glob",
			"--json-schema", AiSchema,
		}) {
			start.ArgumentList.Add(arg);
		}
		start.ArgumentList.Add("--settings");
		start.ArgumentList.Add(NoApiKeySettings);
		Process process;
		try {
			process = Process.Start(start)!;
		} catch (Exception e) {
			return ToJson(new { error = $"Could not start Claude Code (`claude`): {e.Message}" });
		}
		await process.StandardInput.WriteAsync(prompt);
		process.StandardInput.Close();
		var output = process.StandardOutput.ReadToEndAsync();
		var errors = process.StandardError.ReadToEndAsync();
		using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
		try {
			await process.WaitForExitAsync(timeout.Token);
		} catch (OperationCanceledException) {
			process.Kill(entireProcessTree: true);
			return ToJson(new { error = "The AI pass took longer than 8 minutes and was stopped." });
		}
		var text = await output;
		string result;
		JsonNode? review = null;
		try {
			var envelope = JsonNode.Parse(text)!;
			result = envelope["result"]?.GetValue<string>() ?? "";
			review = envelope["structured_output"]?.DeepClone();
		} catch (Exception) {
			return ToJson(new { error = "Claude Code did not return JSON.", detail = Clip(text + await errors) });
		}
		if (review == null) {
			var match = Regex.Match(result, @"\{[\s\S]*\}");
			try {
				review = match.Success ? JsonNode.Parse(match.Value) : null;
			} catch (Exception) {
				// Reported below with the raw text.
			}
		}
		if (review == null) {
			return ToJson(new { error = "The AI answer had no readable verdicts.", detail = Clip(result) });
		}
		var json = review.ToJsonString();
		Directory.CreateDirectory(cacheDir);
		await File.WriteAllTextAsync(cacheFile, json);
		return json;
	}

	const string AiSchema = """
		{"type":"object","additionalProperties":false,"required":["findings","aiRules"],"properties":{
		 "findings":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["id","verdict","confidence","reason"],"properties":{
		  "id":{"type":"string"},"verdict":{"type":"string","enum":["problem","accepted","false-positive","unsure"]},
		  "confidence":{"type":"string","enum":["high","medium","low"]},"reason":{"type":"string"},"fix":{"type":"string"}}}},
		 "aiRules":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["rule","passed","reason"],"properties":{
		  "rule":{"type":"string"},"passed":{"type":"boolean"},"reason":{"type":"string"}}}}}}
		""";

	static string Clip(string s) => s.Length > 2000 ? s[..2000] + "…" : s;

	static string AiPrompt(AnalysisResult a) {
		var sb = new StringBuilder();
		sb.AppendLine($$"""
			You are reviewing the architecture of {{Profile.Current.Describe()}} in the current folder.
			A static analysis produced the findings below. For each one, read the cited code and give a verdict:
			- problem: the code goes against what the module is for, and a concrete fix applies;
			- accepted: deliberate and fine (a data type, a registration, a shared kit, an endpoint);
			- false-positive: the analysis misread the code;
			- unsure: the code does not settle it. Prefer unsure to guessing.
			Every reason must cite file:line you actually read. Be brief. Do not change any file.
			Then check each "AI rule" against the code in scope and say whether it holds, again citing file:line.
			Answer in the structured output: one entry in findings per finding id below, and one entry in aiRules per AI rule (copy the rule text).
			""");
		sb.AppendLine($"Scope: {string.Join(", ", a.Scope)}");
		sb.AppendLine();
		sb.AppendLine("Findings:");
		foreach (var r in a.Rules.Where(r => !r.Passed)) {
			sb.AppendLine($"- id rule:{r.Name}: {r.Summary}{(r.Why != null ? $" Why the rule exists: {r.Why}" : "")}");
			foreach (var v in r.Violations.Take(6)) {
				sb.AppendLine($"    {v.Text}");
			}
		}
		foreach (var u in a.Units.Where(u => u.Class == "shallow").Take(5)) {
			sb.AppendLine($"- id unit:{u.Path}: shallow module. {u.Why} Most used: {string.Join("; ", u.TopInterface.Take(5).Select(e => $"{e.Name} by {e.Users} at {e.At.File}:{e.At.Line}"))}");
		}
		foreach (var c in a.Classes.Where(c => c.Flags.Count > 0).Take(8)) {
			sb.AppendLine($"- id class:{c.Path}: {string.Join("; ", c.Flags)} ({c.File})");
		}
		if (a.AiRules.Count > 0) {
			sb.AppendLine();
			sb.AppendLine("AI rules:");
			foreach (var rule in a.AiRules) {
				sb.AppendLine($"- {rule}");
			}
		}
		return sb.ToString();
	}

	// ---- text output -----------------------------------------------------------

	/// The analysis as plain text, for the command line and for agents.
	public static string ToText(AnalysisResult a) {
		var sb = new StringBuilder();
		sb.AppendLine($"Scope: {string.Join(", ", a.Scope)} (commit {a.Commit})");
		foreach (var e in a.Errors) {
			sb.AppendLine($"! {e}");
		}
		if (a.Units.Count > 0) {
			sb.AppendLine();
			sb.AppendLine("Modules (depth = lines per entry point outside code uses):");
			foreach (var u in a.Units) {
				sb.AppendLine($"  {u.Class,-8} {u.Depth?.ToString() ?? "-",5}  {u.Path}  ({u.Lines:N0} lines, {u.Interface} entry points, {u.ExposedTypes}/{u.Types} types used outside, used by {u.UsedBy.Count})");
			}
		}
		var flagged = a.Classes.Where(c => c.Flags.Count > 0).ToList();
		sb.AppendLine();
		sb.AppendLine($"Classes: {a.Classes.Count}, flagged {flagged.Count}");
		foreach (var c in flagged.Take(25)) {
			sb.AppendLine($"  {c.Name}: {string.Join("; ", c.Flags)}");
		}
		if (a.Rules.Count > 0 || a.AiRules.Count > 0) {
			sb.AppendLine();
			sb.AppendLine("Rules:");
			foreach (var r in a.Rules) {
				sb.AppendLine($"  {(r.Passed ? "PASS" : "FAIL")}  {r.Summary}");
				if (!r.Passed && r.Why != null) {
					sb.AppendLine($"        Why this rule: {r.Why}");
				}
				foreach (var v in r.Violations.Take(10)) {
					sb.AppendLine($"        - {v.Text}");
				}
			}
			foreach (var ai in a.AiRules) {
				sb.AppendLine($"  AI    {ai} (needs the AI pass)");
			}
		}
		return sb.ToString();
	}
}
