# ArchMap

ArchMap reads a C# solution and shows you where its design has gaps. It draws the code as a map of projects, namespaces and classes. Then it lists the problems it finds, and it shows each one on the map with the file and the line.

It looks for five kinds of problem:

- **Breaks an AI contract.** A class marked `[AiContractedModule]` splits its namespace into a `Contract` that people change and an `AiImpl` that agents may change. ArchMap checks the same four rules as the build's analyzer: every type is in Contract or AiImpl, AiImpl uses only what the module allows (`[AiImplMayUse]`), nothing outside the module uses AiImpl (`[AiImplMayBeUsedBy]` allows a class), and no AiImpl type shows in Contract's public signatures. Each break is a red line on the map, and the module's bubbles are ringed and striped.

- **Writes to another module's table.** A table belongs to the module that holds its entity class. When other modules write it directly, they skip its rules, its cache and its audit fields.
- **Modules that use each other.** Module A uses B a lot, but B also uses A in a few places. Those few links are usually the wrong way round, and they tie the two modules together.
- **Shallow modules.** Many other modules use many small parts of a module for little code. They depend on its details, so a small change in it breaks them.
- **Classes that do too much.** Large, complex classes. ArchMap shows the groups of methods in each class that share no state: each group is a class that you can extract.

ArchMap only reads your code. It never changes it.

## Start

You need the .NET 10 SDK, Node 22 or later, and pnpm.

```bash
git clone https://github.com/joatansampaio/ArchMap.git
cd ArchMap
pnpm install
pnpm serve
```

Open http://127.0.0.1:8765/. The first time, the page asks which solution to scan. Choose a folder that holds a `.sln` or `.slnx` file. The page also lists the solutions that it finds in your home folder. ArchMap remembers your choice, so the next `pnpm serve` scans it at once.

Build your solution before you scan it. ArchMap reads the packages from the build output. Without a build, the scan still works, but it knows less about types from NuGet packages.

## Use the page

- **Problems** are in the side panel, grouped by kind. Low problems are behind a **Show low** button.
- **Click a problem** to see only its parts on the map. The bad links are red. The panel under the map says why it matters, how to fix it, and every place in the code.
- **Click a red line** to see the places behind that one line.
- **Click any line** on the full map to see every use behind it: which class uses which, how, and where.
- **Back to full map** or Esc leaves a problem.
- **Rescan** reads the code again after you change it.
- **Map settings** (at the top) changes which links show, the level of detail and the colours. **Change** there scans another solution.

The address keeps the problem that you open (`#problem=…`), so a reload returns to it. `#map` opens the full map.

## Check a part of the code against rules

Open **Check a part against rules** in the side panel:

1. Pick a part: select a bubble, or Ctrl-click several bubbles and press **Use picked**.
2. Write rules, or press **New** for a template. **Save** keeps them for next time.
3. Press **Run**. In less than a second, you see each rule pass or fail, with every place that breaks it. You also see the depth of each module and the measures of each class.

A rules file looks like this:

```yaml
scope: Shop.Domain/Orders                  # or a list
rules:
  - must-not-depend-on: [Shop.Domain/Billing]
    why: Billing reads orders, never the other way round.     # shown when it fails
  - must-not-be-used-by: [Shop.Api]
  - entry-points-only: ["*Handler", "*Request", "*Response"]  # others may use only these types
  - writes-only-tables: [Order*]
  - tables-written-only-here: [Order*]                        # nobody else writes them
  - no-two-way-dependencies: true
  - min-depth: 100
  - class-limits: { wmc: 60, lcom4: 2, method-complexity: 15, parameters: 6, lines: 800, uses: 25, inheritance: 3 }
  - ai: Order totals are computed in one place.               # checked by Ask AI
```

A path covers everything inside it: `Shop.Domain/Billing` covers `Shop.Domain/Billing/Invoices`. `*` matches any text in paths, type names and table names.

**Ask AI** (optional) asks Claude Code to read the code behind each finding and say if it is a real problem. Claude only reads the code, and it cites the file and line. Ask AI works only with a Claude subscription login. It removes API keys and cloud settings from the run, so it never bills an API account. ArchMap saves the answers, so a second run on the same code is free.

## What ArchMap reads

- **Projects:** every C# project in the solution. Each project is a top bubble on the map, and each namespace inside it is a module (without the project's root namespace). Test projects and analyzer projects (Roslyn components) stay out.
- **Links between classes:** a class uses another class's type, method, constructor or properties.
- **Messages:** sends through a bus or mediator (Wolverine, MediatR, MassTransit) to a `Handle` or `Consume` method, and Akka `Tell` and `Ask`.
- **Tables:** `CREATE TABLE` in any `.sql` file, and the `DbSet` properties of Entity Framework. ArchMap finds reads and writes in Entity Framework calls, raw SQL text, NPoco and Dapper.

The web project only uses the other projects, so the module checks leave it out.

## How it measures

**Module depth** is the number of lines in a module, divided by the number of entry points that other modules use. The idea comes from John Ousterhout's "deep modules": a good module hides a lot of code behind a few entry points.

| Class | Meaning |
| --- | --- |
| deep | 100 or more lines for each entry point |
| medium | between deep and shallow |
| shallow | fewer than 40 lines for each entry point |
| toolkit | shallow, but others mostly use its static helpers or base classes |
| data | only records, DTOs and enums |
| contracts | mostly interfaces and the records they pass |
| closed | nothing outside uses it directly |

**Class measures:** total complexity (WMC), groups of methods that share no state (LCOM4), the types it uses, the types that use it, inheritance depth, and the most complex method. A class is a "god class" with WMC 50 or more, 300 lines or more, and 3 or more method groups or 20 or more used types.

The limits are constants at the top of `Analysis.cs`. They come from one large solution, so check the results on your code before you trust them.

## Command line

```bash
pnpm map --problems                        # the problem list as text; exits with 2 when a problem is high
pnpm map --analyze Shop.Domain/Orders      # measures for one part
pnpm map --analyze --rules my-rules.yaml   # check a rules file; exits with 2 when a rule fails
pnpm map --repo ~/src/Shop                 # scan another solution, and remember it
node query.mjs help                        # questions about the last scan, without a new scan
node query.mjs why Shop.Api Shop.Domain/Orders   # every link between two parts, with file and line
```

## Where your files go

ArchMap writes nothing into its own folder or into your solution. It keeps everything in `~/.local/share/arch-map`:

- `config.json`: the solution to scan.
- `rules/`: your rules files.
- `profiles/`: optional profiles (see below).
- `out/`: the last scan, a report for agents, and the saved AI answers.

Use `--data <folder>` or `ARCH_MAP_DATA` to choose another folder.

## Profiles

A profile changes how ArchMap reads one solution. Use one when the general rules do not fit, for example to scan only some projects, to give projects short names, or to name the folder that holds your table scripts. Put a JSON file in `~/.local/share/arch-map/profiles/`:

```jsonc
{
	"solution": "Shop.sln",                       // the solution file that this profile is for
	"name": "Shop",
	"projects": [                                 // only these projects; "dir" is relative to the solution
		{ "name": "Shop.Core", "dir": "src/Shop.Core", "prefix": "core" },
		{ "name": "Shop.Web", "dir": "src/Shop.Web", "prefix": "web" }
	],
	"main": ["core"],                             // the projects that the module checks look at
	"api": "web",                                 // the web project, if any
	"schemaDirs": ["src/Shop.Core/Db"],           // where the CREATE TABLE scripts are
	"schemaWriters": ["core/Db"],                 // modules that write every table on purpose
	"testSupport": ["core/Testing"],              // test setup inside the code; it does not count as a user
	"tablesByScript": true                        // put a table under the module whose own script creates it
}
```

## Limits

- ArchMap cannot see dependency injection, reflection, SQL built at runtime, or actors found by name.
- A message sent through an interface reaches every class that implements it, so it can show as coupling.
- With Entity Framework, a change that `SaveChanges` saves later does not show as a write. Only the call on the `DbSet` does.
- All projects go into one compilation. Two projects that declare the same full type name can mix up.

## For AI agents

`AGENTS.md` says how to judge findings and how to change the tool.

## License

MIT. See `LICENSE`.
