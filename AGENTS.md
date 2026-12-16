# AGENTS.md

ArchMap reads a C# solution with Roslyn and finds design problems: writes to another module's tables, modules that use each other, shallow modules and god classes. It never changes the code that it reads. `README.md` is the user guide.

There are two jobs here. Read the section for yours.

## Job 1: judge findings for a user

Each finding is a candidate, not a fact. A finding is real only after you read the code.

Get the findings:

```bash
pnpm map --problems                          # the problem list, with file:line for each place
node query.mjs candidates --min-score 60     # the wider report from the last scan
node query.mjs why <from> <to>               # every link between two parts, with file:line
node query.mjs used-by <node>                # what depends on a part
```

For each finding that you look at:

1. Read the cited lines, with enough context to see what the code does.
2. Look at the history of those lines (`git log -L` or blame). The commit message or work item often says why the link exists.
3. Give one verdict and a confidence (high, medium or low), with a one-line reason that cites `file:line`:
   - **problem**: the link goes against what the two modules are for, and a known fix applies.
   - **accepted**: the link is deliberate. Examples: a composition root or registration, a migration, seed, import or sync that writes many tables, a shared value type, an endpoint for integrations.
   - **false-positive**: the scan misread the code. Examples: `nameof`, comments, a generic or base-class handler, a route the scan cannot see, SQL built at runtime.
   - **unsure**: the code does not settle it. Say what can settle it. Do not change unsure to problem.
4. Double-check every **problem** with a second agent. Give it only the finding, its evidence and this rubric, not your verdict. Ask it to argue that the link is deliberate, then to give its own verdict. If the two verdicts differ, report **unsure** with both arguments.

Report one table: finding, verdict, confidence, reason with `file:line`, and a fix for each problem. Put problems first. Name the findings that you did not look at.

Do not change the scanned code because of a finding unless the user asks for it.

The scan cannot see dependency injection, reflection, SQL built at runtime, cascading or scheduled messages, or actors found by name. Look for those in step 2.

## Job 2: change the tool

### Where things are

| File | What it does |
| --- | --- |
| `Profile.cs` | Finds the solution, reads its `.sln` or `.slnx`, picks projects, leaves out test projects, and loads profile files from `<data>/profiles/`. |
| `CSharpScan.cs` | One Roslyn compilation of all projects. Types, links, messages, actor sends, and table use (SQL text, NPoco, Dapper, Entity Framework). |
| `Graph.cs` | The tree of projects, namespaces and classes, and the links between classes. |
| `ClassFacts.cs` | For each class: methods, complexity, cohesion (LCOM4 groups), and the members that other classes use. |
| `Analysis.cs` | Module depth and class, class measures and flags. All limits are constants at the top. |
| `Problems.cs` | The problem list that the page and `--problems` show. Start here to change a check. |
| `Report.cs` | `out/arch-report.md` and `.json`: the wider candidate list for agents. |
| `Rules.cs` | The rules file and each rule check. |
| `LinkDetails.cs` | What the page shows when you click a line. |
| `Server.cs` | The local web server, its API, and the Ask AI pass. |
| `Config.cs` | The saved solution (`config.json`) and the search for solutions on the first run. |
| `Program.cs` | Command-line options, the data folder, and `Workspace.Scan`, which builds the page. |
| `viewer/` | The page: `index.html`, `viewer.js` (d3), `viewer.css`, and `setup.html` (first run). |
| `query.mjs` | Answers questions from the last scan without a new scan. |

### Rules that keep the tool useful

- **General first.** The scan and the checks read `Profile.Current`. Never write a fixed project name, prefix or folder into a check. A habit of one codebase goes into a profile field, not into the code.
- **No files in the repo or the scanned solution.** Everything the tool writes goes into the data folder: `~/.local/share/arch-map`, or `--data`, `ARCH_MAP_DATA` or `$XDG_DATA_HOME`. That folder holds `config.json`, `rules/`, `profiles/` and `out/`.
- **Stable output.** Two scans of the same code must give the same text, line for line. Keep results in file order and sort with a full key. This is what makes a before-and-after compare possible.
- **Stable ids.** Problem ids (`two-way:Shop.Domain/Orders`) and paths are what rules and users refer to. Do not change their shape without a reason.
- **A check must find real problems.** Before you add or loosen a check, read a sample of what it finds in real code, and say how many are real. Noise makes people stop reading the list.
- **Ask AI stays subscription-only.** `Server.cs` checks `claude auth status` for a claude.ai login, and it removes every API key and cloud provider setting from the run. Keep both.

### Build and check

```bash
pnpm install                 # d3, which the scan puts into the page
dotnet build -c Release      # warnings fail the build
pnpm serve                   # http://127.0.0.1:8765/
```

- A C# change needs a build and a server restart. A change in `viewer/` shows on a browser refresh: the server builds the page from `viewer/` on every request.
- There are no unit tests yet. Before you call a change done:
  1. Save `pnpm map --repo <solution> --problems` from before the change.
  2. Run it again after the change, and explain each line that changed.
  3. Do this on two different solutions, for example a layered one with Entity Framework and one with raw SQL.
- Check the page in a browser, not only the build. Open a problem, click a red line, and read the panel.
- Use `--data <temp folder>` for tests, so you do not change the user's saved solution.

### Known traps

- `Profile.Current` is static. It holds the profile of the last scan, and the server scans one solution at a time.
- All projects go into one compilation. Two projects with the same full type name can mix up.
- A record with helper methods does not count as data (`ClassFacts.IsData`). The "contracts" module class allows for that.
- Entity Framework writes count only on the `DbSet` call (`Add`, `Remove`, `ExecuteDelete`…), not on `SaveChanges`.

### Style

- Tabs for indentation in C#, JavaScript, CSS, HTML, JSON and Markdown. YAML and printed help text use spaces.
- Text that users read (the page, problem texts, the README) uses short, plain sentences: say what happens and what to do.

## Git

The user commits and pushes. Do not commit or push unless the user asks for it in this conversation.
