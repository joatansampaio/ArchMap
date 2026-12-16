namespace ArchMap;

using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// Reads the projects of a profile with Roslyn and adds their types and the
/// references, messages, actor sends and table use between them to the graph.
public class CSharpScan {
	static readonly HashSet<string> BusMethods = ["InvokeForTenantAsync", "InvokeAsync", "PublishAsync", "Publish", "SendAsync", "Send", "ScheduleAsync", "Schedule"];
	static readonly HashSet<string> ActorMethods = ["Tell", "Ask", "Forward"];
	static readonly HashSet<string> ActorReceives = ["Receive", "ReceiveAsync", "Command", "CommandAsync", "Recover"];
	static readonly HashSet<string> HandlerMethods = ["Handle", "HandleAsync", "Consume", "ConsumeAsync"];
	static readonly HashSet<string> PocoReads = [
		"Fetch", "FetchAsync", "Query", "QueryAsync", "Single", "SingleAsync", "SingleOrDefault", "SingleOrDefaultAsync",
		"First", "FirstAsync", "FirstOrDefault", "FirstOrDefaultAsync", "SingleById", "SingleByIdAsync",
		"SingleOrDefaultById", "SingleOrDefaultByIdAsync", "Page", "PageAsync", "SkipTake", "SkipTakeAsync", "Exists", "ExistsAsync",
	];
	static readonly HashSet<string> PocoWrites = [
		"Insert", "InsertAsync", "Update", "UpdateAsync", "Save", "SaveAsync", "Delete", "DeleteAsync",
		"InsertBatch", "InsertBatchAsync", "UpdateBatch", "UpdateBatchAsync", "InsertBulk", "InsertBulkAsync",
	];
	// Entity Framework: calls on a DbSet that change the table. Any other use of the set reads it.
	static readonly HashSet<string> EfWrites = [
		"Add", "AddAsync", "AddRange", "AddRangeAsync", "Update", "UpdateRange", "Remove", "RemoveRange",
		"Attach", "AttachRange", "ExecuteDelete", "ExecuteDeleteAsync", "ExecuteUpdate", "ExecuteUpdateAsync",
	];

	static readonly Regex LooksLikeSql = new(
		@"(\bselect\b[\s\S]*\bfrom\b)|(\binsert\s+into\b)|(\bupdate\b[\s\S]*\bset\b)|(\bdelete\s+from\b)|(\bmerge\b[\s\S]*\busing\b)|(^\s*(from|where|join)\b)|(\bjoin\b[\s\S]*\bon\b)",
		RegexOptions.IgnoreCase | RegexOptions.Compiled);
	static readonly Regex TableUse = new(
		@"\b(from|join|into|update|merge|truncate\s+table|delete\s+from|delete)\s+(?:\[?dbo\]?\s*\.\s*)?\[?([A-Za-z_]\w*)\]?",
		RegexOptions.IgnoreCase | RegexOptions.Compiled);
	static readonly Regex CreateTable = new(
		@"CREATE\s+(TABLE|VIEW|OR\s+ALTER\s+VIEW)\s+(?:\[?dbo\]?\s*\.\s*)?\[?([A-Za-z_]\w*)\]?",
		RegexOptions.IgnoreCase | RegexOptions.Compiled);

	readonly string _root;
	readonly Profile _profile;
	readonly Graph _graph;
	// Entity Framework: each DbSet property of a DbContext, and each entity type, with its table.
	readonly Dictionary<IPropertySymbol, string> _efSets = new(SymbolEqualityComparer.Default);
	readonly Dictionary<ITypeSymbol, string> _efEntities = new(SymbolEqualityComparer.Default);

	readonly Dictionary<INamedTypeSymbol, Node> _types = new(SymbolEqualityComparer.Default);
	// Table name (any case) -> (proper name, schema file group or null, is view)
	readonly Dictionary<string, (string Name, string? Group, bool View)> _tables = new(StringComparer.OrdinalIgnoreCase);

	public Dictionary<string, Node> Tables { get; } = new(StringComparer.OrdinalIgnoreCase);
	/// Shape, cohesion and complexity of every type, keyed by its node.
	public Dictionary<Node, ClassFacts> Classes { get; } = new();
	/// Every distinct use of a type or of one of its members from another type, with the first place it happens.
	public List<MemberUse> MemberUses { get; } = new();
	/// Every type off the map that each class uses, once per class and type.
	public List<OutsideUse> OutsideUses { get; } = new();
	/// The types in each class's surface, once per member and type.
	public List<Exposure> Exposures { get; } = new();
	/// Classes marked [AiContractedModule], and what their checks found.
	public List<ContractModule> ContractModules { get; } = new();
	public List<Problem> ContractProblems { get; private set; } = new();
	/// The C# entity that maps each table ([TableName] or the same name). Its module owns the table.
	public Dictionary<string, Node> TableEntities { get; } = new(StringComparer.OrdinalIgnoreCase);
	/// Every table read and write, each with its place and, for SQL, the whole statement text.
	public List<TableUse> TableUses { get; } = new();

	public CSharpScan(Profile profile, Graph graph) {
		_root = profile.Root;
		_profile = profile;
		_graph = graph;
	}

	public void Run() {
		ReadSchema();

		var sources = SourceFiles().ToList();
		var parse = new CSharpParseOptions(LanguageVersion.Preview);

		var sourceTrees = sources.AsParallel().AsOrdered()
			.Select(s => (Tree: CSharpSyntaxTree.ParseText(File.ReadAllText(s.File), parse, s.File), s.Prefix))
			.ToList();
		var usings = CSharpSyntaxTree.ParseText(ImplicitUsings, parse, "ImplicitUsings.g.cs");

		var compilation = CSharpCompilation.Create(
			"arch-map",
			sourceTrees.Select(t => t.Tree).Append(usings),
			References(),
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Disable));
		Console.WriteLine($"  parsed {sourceTrees.Count} source files from {_profile.Projects.Count} project(s){(_profile.SkippedTests.Count > 0 ? $"; left out tests: {string.Join(", ", _profile.SkippedTests)}" : "")}{(_profile.SkippedAnalyzers.Count > 0 ? $"; left out analyzers: {string.Join(", ", _profile.SkippedAnalyzers)}" : "")}");

		ReadEntityFramework(compilation, sourceTrees.Select(t => t.Tree));
		DeclareTypes(compilation, sourceTrees);

		// In file order, so the first place of each use (the sample a problem shows) is the same on every run.
		var results = new TreeResult[sourceTrees.Count];
		Parallel.For(0, sourceTrees.Count, i => results[i] = ScanTree(compilation.GetSemanticModel(sourceTrees[i].Tree), sourceTrees[i].Tree));

		Apply([.. results]);
		ContractProblems = AiContract.Check(this, _graph);
	}

	/// Every table and view that a SQL script creates. The profile names the schema folders;
	/// without them, every .sql file in the solution counts. With TablesByScript, tables in a
	/// module's own script (Orders.sql) are grouped under that module.
	void ReadSchema() {
		var files = _profile.SchemaDirs.Length > 0
			? _profile.SchemaDirs.Select(d => Path.Combine(_root, d)).Where(Directory.Exists)
				.SelectMany(d => Directory.EnumerateFiles(d, "*.*", SearchOption.AllDirectories)).Where(f => f.EndsWith(".sql") || f.EndsWith(".cs"))
			: Profile.FilesUnder(_root, "*.sql");
		foreach (var file in files.Order(StringComparer.Ordinal)) {
			var stem = Path.GetFileNameWithoutExtension(file);
			string? group = _profile.TablesByScript && file.EndsWith(".sql") && !stem.All(char.IsDigit) && !file.Contains($"{Path.DirectorySeparatorChar}Views{Path.DirectorySeparatorChar}") ? stem : null;
			foreach (Match m in CreateTable.Matches(File.ReadAllText(file))) {
				var name = m.Groups[2].Value;
				var view = !m.Groups[1].Value.Equals("TABLE", StringComparison.OrdinalIgnoreCase);
				_tables.TryAdd(name, (name, group, view));
			}
		}
		Console.WriteLine($"  found {_tables.Count} tables and views in SQL scripts");
	}

	/// Every C# file of every project, with the prefix of the project that owns it. A project
	/// inside another project's folder owns its own files. Generated code stays out.
	IEnumerable<(string File, string Prefix)> SourceFiles() {
		var sep = Path.DirectorySeparatorChar;
		var byDepth = _profile.Projects.OrderByDescending(p => p.Dir.Length).ToList();
		return _profile.Projects
			.SelectMany(p => Profile.FilesUnder(p.Dir, "*.cs"))
			.Distinct()
			.Where(f => !f.Contains($"{sep}Internal{sep}Generated{sep}") && !f.EndsWith(".g.cs") && !f.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase))
			.Select(f => (File: f, byDepth.First(p => f.StartsWith(p.Dir + sep)).Prefix))
			.OrderBy(f => _profile.Projects.FindIndex(p => p.Prefix == f.Prefix))
			.ThenBy(f => f.File, StringComparer.Ordinal);
	}

	/// The DbSet properties of every DbContext in the code, and the table each one maps:
	/// the entity's [Table] name, else the property name.
	void ReadEntityFramework(CSharpCompilation compilation, IEnumerable<SyntaxTree> trees) {
		foreach (var tree in trees) {
			var model = compilation.GetSemanticModel(tree);
			foreach (var decl in tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()) {
				if (model.GetDeclaredSymbol(decl) is not INamedTypeSymbol type || !IsDbContext(type)) {
					continue;
				}
				foreach (var property in type.GetMembers().OfType<IPropertySymbol>()) {
					if (property.Type is not INamedTypeSymbol { Name: "DbSet", TypeArguments.Length: 1 } set) {
						continue;
					}
					var entity = set.TypeArguments[0];
					var table = TableAttribute(entity) ?? property.Name;
					_tables.TryAdd(table, (table, null, false));
					_efSets[property] = _tables[table].Name;
					_efEntities.TryAdd(entity.OriginalDefinition, _tables[table].Name);
				}
			}
		}
		if (_efSets.Count > 0) {
			Console.WriteLine($"  found {_efSets.Count} Entity Framework table(s)");
		}
	}

	static bool IsDbContext(INamedTypeSymbol type) {
		for (var t = type.BaseType; t != null; t = t.BaseType) {
			if (t.Name is "DbContext" or "IdentityDbContext") {
				return true;
			}
		}
		return false;
	}

	static string? TableAttribute(ITypeSymbol type) => type.GetAttributes()
		.FirstOrDefault(a => a.AttributeClass?.Name is "TableAttribute" or "Table")?.ConstructorArguments.FirstOrDefault().Value as string;

	IEnumerable<MetadataReference> References() {
		var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		var tpa = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
		foreach (var path in tpa) {
			byName.TryAdd(Path.GetFileName(path), path);
		}
		var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
		var aspRoot = Path.GetFullPath(Path.Combine(runtimeDir, "..", "..", "Microsoft.AspNetCore.App"));
		var binDirs = new List<string>();
		if (Directory.Exists(aspRoot)) {
			var version = Path.GetFileName(runtimeDir);
			var match = Path.Combine(aspRoot, version);
			binDirs.Add(Directory.Exists(match) ? match : Directory.GetDirectories(aspRoot).Order().Last());
		}
		// Each project's last build: the first bin folder that holds its own dll. Projects not built
		// yet still scan; types from their packages then stay unresolved.
		var own = _profile.Projects.Select(p => p.Name + ".dll").ToHashSet(StringComparer.OrdinalIgnoreCase);
		foreach (var project in _profile.Projects) {
			var bin = Path.Combine(project.Dir, "bin");
			if (!Directory.Exists(bin)) {
				continue;
			}
			var built = Directory.EnumerateFiles(bin, project.Name + ".dll", SearchOption.AllDirectories).Select(Path.GetDirectoryName).FirstOrDefault();
			if (built != null) {
				binDirs.Add(built);
			}
		}
		foreach (var dir in binDirs) {
			foreach (var dll in Directory.EnumerateFiles(dir, "*.dll")) {
				var name = Path.GetFileName(dll);
				if (own.Contains(name) || byName.ContainsKey(name) || !IsManaged(dll)) {
					continue;
				}
				byName[name] = dll;
			}
		}
		return byName.Values.Where(IsManaged).Select(p => MetadataReference.CreateFromFile(p));
	}

	static bool IsManaged(string dll) {
		try {
			AssemblyName.GetAssemblyName(dll);
			return true;
		} catch (Exception) {
			return false;
		}
	}

	static IEnumerable<MemberDeclarationSyntax> TopLevelTypes(SyntaxNode root)
		=> root.DescendantNodes(n => n is not BaseTypeDeclarationSyntax and not DelegateDeclarationSyntax)
			.OfType<MemberDeclarationSyntax>()
			.Where(n => n is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax);

	/// Creates one node per top-level type, placed by project and then namespace. Nested types fold
	/// into their parent.
	void DeclareTypes(CSharpCompilation compilation, List<(SyntaxTree Tree, string Prefix)> trees) {
		var rootNamespaces = _profile.Projects.ToDictionary(p => p.Prefix, RootNamespace);
		foreach (var (tree, prefix) in trees) {
			var model = compilation.GetSemanticModel(tree);
			var repoRelative = Path.GetRelativePath(_root, tree.FilePath).Replace('\\', '/');

			foreach (var decl in TopLevelTypes(tree.GetRoot())) {
				if (model.GetDeclaredSymbol(decl) is not INamedTypeSymbol symbol) {
					continue;
				}
				var lines = tree.GetLineSpan(decl.Span);
				var loc = lines.EndLinePosition.Line - lines.StartLinePosition.Line + 1;
				if (!_types.TryGetValue(symbol, out var node)) {
					var name = symbol.Arity > 0 ? $"{symbol.Name}<{symbol.Arity}>" : symbol.Name;
					node = _graph.Leaf($"{prefix}/{NamespacePath(symbol, rootNamespaces[prefix])}/{name}", KindOf(symbol));
					node.File = repoRelative;
					node.Detail = symbol.ContainingNamespace?.ToDisplayString();
					_types[symbol] = node;
					if (ContractModule.Read(symbol, node, prefix, FullName) is { } module) {
						ContractModules.Add(module);
					}
					if (TableFor(symbol) is { } table && (symbol.Name.Equals(table, StringComparison.OrdinalIgnoreCase) || !TableEntities.ContainsKey(table))) {
						TableEntities[table] = node;
					}
				}
				node.Loc += loc;
				node.Abstract = symbol.IsAbstract || symbol.TypeKind == TypeKind.Interface;
			}
		}
		Console.WriteLine($"  declared {_types.Count} types");
	}

	/// The project's root namespace: its RootNamespace setting, else the name .NET gives it by default.
	static string RootNamespace(SourceProject project) {
		var csproj = Path.Combine(project.Dir, project.Name + ".csproj");
		var match = File.Exists(csproj) ? Regex.Match(File.ReadAllText(csproj), @"<RootNamespace>\s*([^<\s]+)\s*</RootNamespace>") : null;
		return match is { Success: true } ? match.Groups[1].Value : project.Name.Replace('-', '_');
	}

	/// Where a type goes inside its project: its namespace without the project's root namespace, one
	/// level per part. A type in the root namespace (or none) goes under (root); one in a namespace
	/// outside the root keeps its whole namespace.
	static string NamespacePath(INamedTypeSymbol symbol, string root) {
		var ns = symbol.ContainingNamespace is { IsGlobalNamespace: false } n ? n.ToDisplayString() : "";
		var rest = ns == root ? "" : ns.StartsWith(root + ".") ? ns[(root.Length + 1)..] : ns;
		return rest == "" ? "(root)" : rest.Replace('.', '/');
	}

	static string KindOf(INamedTypeSymbol symbol) {
		if (symbol.Name.EndsWith("Controller") && symbol.TypeKind == TypeKind.Class) {
			return "controller";
		}
		if (symbol.Name.EndsWith("Handler") || symbol.Name.EndsWith("Consumer")) {
			return "handler";
		}
		if (symbol.Name.EndsWith("Actor")) {
			return "actor";
		}
		return symbol.TypeKind switch {
			TypeKind.Interface => "interface",
			TypeKind.Enum => "enum",
			_ => symbol.IsRecord ? "record" : "type",
		};
	}

	class TreeResult {
		public Dictionary<(Node From, Node To), int> Refs { get; } = new();
		public Dictionary<(Node From, Node To), List<Evidence>> RefSamples { get; } = new();
		public List<(Node From, INamedTypeSymbol Message, string Kind, Evidence At)> Sends { get; } = new();
		public List<(INamedTypeSymbol Message, Node Handler, string Kind)> Handlers { get; } = new();
		public List<(Node From, string Table, bool Write, Evidence At, string? Sql)> TableUses { get; } = new();
		public List<ClassFacts> Facts { get; } = new();
		public Dictionary<(Node From, Node Target, string Member), Evidence> MemberUses { get; } = new();
		public Dictionary<(Node From, string Type), Evidence> OutsideUses { get; } = new();
		public Dictionary<(Node From, string Member, string Type), (Node? Target, Evidence At)> Exposures { get; } = new();
	}

	TreeResult ScanTree(SemanticModel model, SyntaxTree tree) {
		var result = new TreeResult();
		foreach (var decl in TopLevelTypes(tree.GetRoot())) {
			if (model.GetDeclaredSymbol(decl) is not INamedTypeSymbol self) {
				continue;
			}
			if (!_types.TryGetValue(self, out var from)) {
				continue;
			}
			var facts = new ClassFacts { Node = from };
			ClassFacts.Collect(facts, model, decl, self, EvidenceAt);
			result.Facts.Add(facts);
			ScanReferences(model, decl, from, result);
			ScanSurface(model, decl, from, result);
			ScanHandlers(model, decl, from, result);
			ScanInvocations(model, decl, from, result);
			ScanEntityFramework(model, decl, from, result);
			ScanSql(model, decl, from, result);
		}
		return result;
	}

	void ScanReferences(SemanticModel model, SyntaxNode decl, Node from, TreeResult result) {
		foreach (var name in decl.DescendantNodes().OfType<SimpleNameSyntax>()) {
			var info = model.GetSymbolInfo(name);
			if (NodeFor(info) is null && OutsideType(info) is { } outside) {
				result.OutsideUses.TryAdd((from, FullName(outside)), EvidenceAt(name));
			}
			if (NodeFor(info) is { } target && target != from) {
				var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
				// Operations (methods, constructors) are named one by one; reading a type's state is
				// recorded as ".state", so a type's data shape counts once however many properties are read.
				var member = symbol switch {
					IMethodSymbol { MethodKind: MethodKind.Constructor } => ".ctor",
					IMethodSymbol m => m.Name,
					IPropertySymbol or IFieldSymbol or IEventSymbol => ".state",
					_ => "",
				};
				result.MemberUses.TryAdd((from, target, member), EvidenceAt(name));
				result.Refs[(from, target)] = result.Refs.GetValueOrDefault((from, target)) + 1;
				if (!result.RefSamples.TryGetValue((from, target), out var samples)) {
					samples = new();
					result.RefSamples[(from, target)] = samples;
				}
				if (samples.Count < Graph.MaxSamples) {
					var at = EvidenceAt(name);
					if (!samples.Any(s => s.Line == at.Line)) {
						samples.Add(at);
					}
				}
			}
		}
	}

	/// The type a name stands for, or whose member it names, when that type is not on the map.
	INamedTypeSymbol? OutsideType(SymbolInfo info) {
		var symbol = info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null);
		var type = symbol switch {
			INamedTypeSymbol t => t,
			IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol => symbol.ContainingType,
			_ => null,
		};
		// An anonymous type is the class's own, so it does not count.
		var top = TopType(type);
		return top is { TypeKind: not TypeKind.Error, IsAnonymousType: false } && !_types.ContainsKey(top) ? top : null;
	}

	static readonly SymbolDisplayFormat FullNameFormat = new(typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces);

	/// A type's full name without generic arguments, such as System.Collections.Generic.List.
	/// A tuple is named for its .NET type, System.ValueTuple.
	static string FullName(INamedTypeSymbol type) => type.IsTupleType ? "System.ValueTuple" : type.ToDisplayString(FullNameFormat);

	// Serialized members that count as surface: the same as the AI contract analyzer, so ArchMap and the build agree.
	static readonly HashSet<string> SerializeAttributes = ["JsonInclude", "JsonExtensionData"];

	/// Records the types in the class's surface: base types and interfaces, primary constructor
	/// parameters, and the signatures of public and protected members and of serialized ones.
	void ScanSurface(SemanticModel model, SyntaxNode decl, Node from, TreeResult result) {
		void Add(string member, ITypeSymbol? type, SyntaxNode at) {
			foreach (var t in TypesIn(type)) {
				var top = TopType(t);
				if (top == null || top.TypeKind == TypeKind.Error || top.IsAnonymousType || top.SpecialType != SpecialType.None) {
					continue;
				}
				result.Exposures.TryAdd((from, member, FullName(top)), (_types.GetValueOrDefault(top), EvidenceAt(at)));
			}
		}
		static bool Shown(ISymbol s) => s.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal
			|| s.GetAttributes().Any(a => a.AttributeClass is { } c && SerializeAttributes.Contains(c.Name.Replace("Attribute", "")));

		foreach (var node in decl.DescendantNodesAndSelf(n => n is TypeDeclarationSyntax)) {
			switch (node) {
				case TypeDeclarationSyntax t when model.GetDeclaredSymbol(t) is INamedTypeSymbol type: {
					if (t.BaseList != null) {
						Add($"{type.Name} base types", type.TypeKind == TypeKind.Class ? type.BaseType : null, t.BaseList);
						foreach (var i in type.Interfaces) {
							Add($"{type.Name} base types", i, t.BaseList);
						}
					}
					foreach (var tp in type.TypeParameters) {
						foreach (var c in tp.ConstraintTypes) {
							Add($"{type.Name}<{tp.Name}> constraint", c, t);
						}
					}
					foreach (var p in t.ParameterList?.Parameters ?? []) {
						Add($"{type.Name}({p.Identifier.Text})", (model.GetDeclaredSymbol(p) as IParameterSymbol)?.Type, p);
					}
					break;
				}
				case DelegateDeclarationSyntax d when model.GetDeclaredSymbol(d) is INamedTypeSymbol { DelegateInvokeMethod: { } invoke } del && Shown(del):
					Add(del.Name, invoke.ReturnType, d);
					foreach (var p in invoke.Parameters) {
						Add(del.Name, p.Type, d);
					}
					break;
				case BaseFieldDeclarationSyntax f:
					foreach (var v in f.Declaration.Variables) {
						if (model.GetDeclaredSymbol(v) is { } field && Shown(field)) {
							Add($"{field.ContainingType.Name}.{field.Name}", field switch { IFieldSymbol x => x.Type, IEventSymbol x => x.Type, _ => null }, f);
						}
					}
					break;
				case MemberDeclarationSyntax m and not BaseTypeDeclarationSyntax when model.GetDeclaredSymbol(m) is { } member && Shown(member): {
					var label = member is IMethodSymbol { MethodKind: MethodKind.Constructor } ? $"new {member.ContainingType.Name}" : $"{member.ContainingType.Name}.{member.Name}";
					switch (member) {
						case IMethodSymbol method:
							Add(label, method.ReturnsVoid ? null : method.ReturnType, m);
							foreach (var p in method.Parameters) {
								Add(label, p.Type, m);
							}
							foreach (var c in method.TypeParameters.SelectMany(tp => tp.ConstraintTypes)) {
								Add(label, c, m);
							}
							break;
						case IPropertySymbol property:
							Add(label, property.Type, m);
							foreach (var p in property.Parameters) {
								Add(label, p.Type, m);
							}
							break;
						case IEventSymbol e:
							Add(label, e.Type, m);
							break;
					}
					break;
				}
			}
		}
	}

	/// A type and every type inside it: array elements and generic arguments, all the way down.
	static IEnumerable<ITypeSymbol> TypesIn(ITypeSymbol? type) {
		switch (type) {
			case null or ITypeParameterSymbol:
				yield break;
			case IArrayTypeSymbol array:
				foreach (var t in TypesIn(array.ElementType)) {
					yield return t;
				}
				yield break;
			case IPointerTypeSymbol pointer:
				foreach (var t in TypesIn(pointer.PointedAtType)) {
					yield return t;
				}
				yield break;
			case INamedTypeSymbol named:
				yield return named;
				foreach (var t in named.TypeArguments.SelectMany(TypesIn)) {
					yield return t;
				}
				yield break;
		}
	}

	Node? NodeFor(SymbolInfo info) {
		var symbol = info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null);
		var type = symbol switch {
			INamedTypeSymbol t => t,
			IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol => symbol.ContainingType,
			_ => null,
		};
		return TopType(type) is { } top ? _types.GetValueOrDefault(top) : null;
	}

	static INamedTypeSymbol? TopType(ITypeSymbol? type) {
		if (type is not INamedTypeSymbol named) {
			return null;
		}
		while (named.ContainingType != null) {
			named = named.ContainingType;
		}
		return named.OriginalDefinition;
	}

	/// Message handlers (Handle/Consume on *Handler and *Consumer classes) and the
	/// messages Akka actors receive.
	void ScanHandlers(SemanticModel model, SyntaxNode decl, Node from, TreeResult result) {
		foreach (var method in decl.DescendantNodes().OfType<MethodDeclarationSyntax>()) {
			if (!HandlerMethods.Contains(method.Identifier.Text) || method.ParameterList.Parameters.Count == 0) {
				continue;
			}
			var owner = method.Parent as TypeDeclarationSyntax;
			var ownerName = owner?.Identifier.Text ?? "";
			if (!ownerName.EndsWith("Handler") && !ownerName.EndsWith("Consumer")) {
				continue;
			}
			if (model.GetDeclaredSymbol(method) is { } symbol && symbol.Parameters[0].Type is INamedTypeSymbol message) {
				result.Handlers.Add((message.OriginalDefinition, from, "message"));
			}
		}
		foreach (var generic in decl.DescendantNodes().OfType<GenericNameSyntax>()) {
			if (!ActorReceives.Contains(generic.Identifier.Text) || generic.Parent is not InvocationExpressionSyntax || generic.TypeArgumentList.Arguments.Count != 1) {
				continue;
			}
			if (model.GetSymbolInfo(generic.TypeArgumentList.Arguments[0]).Symbol is INamedTypeSymbol message) {
				result.Handlers.Add((message.OriginalDefinition, from, "actor"));
			}
		}
	}

	void ScanInvocations(SemanticModel model, SyntaxNode decl, Node from, TreeResult result) {
		foreach (var call in decl.DescendantNodes().OfType<InvocationExpressionSyntax>()) {
			var (name, receiver, typeArgs) = call.Expression switch {
				MemberAccessExpressionSyntax m => (m.Name.Identifier.Text, m.Expression, (m.Name as GenericNameSyntax)?.TypeArgumentList.Arguments),
				MemberBindingExpressionSyntax b => (b.Name.Identifier.Text, (ExpressionSyntax?)null, (b.Name as GenericNameSyntax)?.TypeArgumentList.Arguments),
				GenericNameSyntax g => (g.Identifier.Text, null, g.TypeArgumentList.Arguments),
				IdentifierNameSyntax i => (i.Identifier.Text, null, null),
				_ => ("", null, null),
			};
			var args = call.ArgumentList.Arguments;

			if (BusMethods.Contains(name) && IsBus(model, receiver)) {
				var index = name.EndsWith("ForTenantAsync") ? 1 : 0;
				if (args.Count > index && SourceType(model, args[index].Expression) is { } message) {
					result.Sends.Add((from, message, "message", EvidenceAt(call)));
				}
			} else if (ActorMethods.Contains(name) && receiver != null) {
				if (args.Count > 0 && SourceType(model, args[0].Expression) is { } message) {
					result.Sends.Add((from, message, "actor", EvidenceAt(call)));
				}
			} else if ((PocoReads.Contains(name) || PocoWrites.Contains(name)) && IsDatabase(model, receiver)) {
				var write = PocoWrites.Contains(name);
				ITypeSymbol? poco = null;
				if (typeArgs is { Count: > 0 } ta) {
					poco = model.GetTypeInfo(ta[0]).Type;
				} else if (write && args.Count > 0) {
					poco = model.GetTypeInfo(args[0].Expression).Type;
				}
				if (TableFor(ElementType(poco)) is { } table) {
					result.TableUses.Add((from, table, write, EvidenceAt(call), null));
				}
			}
		}
	}

	/// Uses of a DbSet property: a write when a changing call (Add, Remove, ExecuteDelete…) follows it, else a read.
	void ScanEntityFramework(SemanticModel model, SyntaxNode decl, Node from, TreeResult result) {
		if (_efSets.Count == 0) {
			return;
		}
		foreach (var name in decl.DescendantNodes().OfType<SimpleNameSyntax>()) {
			if (model.GetSymbolInfo(name).Symbol is not IPropertySymbol property || !_efSets.TryGetValue(property.OriginalDefinition, out var table)) {
				continue;
			}
			ExpressionSyntax use = name.Parent is MemberAccessExpressionSyntax access && access.Name == name ? access : name;
			var write = use.Parent is MemberAccessExpressionSyntax next && next.Expression == use && EfWrites.Contains(next.Name.Identifier.Text);
			result.TableUses.Add((from, table, write, EvidenceAt(use), null));
		}
	}

	static bool IsBus(SemanticModel model, ExpressionSyntax? receiver) {
		if (receiver == null) {
			return false;
		}
		var type = model.GetTypeInfo(receiver).Type;
		if (type == null || type.TypeKind == TypeKind.Error) {
			return receiver.ToString().Contains("bus", StringComparison.OrdinalIgnoreCase);
		}
		return type.Name.Contains("Bus") || type.Name.Contains("MessageContext") || type.Name is "IMediator" or "ISender" or "IPublisher" or "IPublishEndpoint" or "ISendEndpoint"
			|| type.AllInterfaces.Any(i => i.Name is "IMessageBus" or "IMediator" or "ISender" or "IPublisher");
	}

	static bool IsDatabase(SemanticModel model, ExpressionSyntax? receiver) {
		if (receiver == null) {
			return false;
		}
		var type = model.GetTypeInfo(receiver).Type;
		if (type == null || type.TypeKind == TypeKind.Error) {
			var text = receiver.ToString();
			return text.EndsWith("Db") || text.EndsWith("db");
		}
		return type.Name is "Database" or "IDatabase" or "DbImpl" or "IDbConnection" or "DbConnection" or "SqlConnection"
			|| type.AllInterfaces.Any(i => i.Name is "IDatabase" or "IDbConnection");
	}

	/// The type of an argument when it is a type declared in this repo.
	static INamedTypeSymbol? SourceType(SemanticModel model, ExpressionSyntax expression) {
		var type = model.GetTypeInfo(expression).Type as INamedTypeSymbol;
		return type != null && type.Locations.Any(l => l.IsInSource) ? type.OriginalDefinition : null;
	}

	static ITypeSymbol? ElementType(ITypeSymbol? type) {
		if (type is IArrayTypeSymbol array) {
			return array.ElementType;
		}
		if (type is INamedTypeSymbol { IsGenericType: true } named && named.TypeArguments.Length == 1 && named.AllInterfaces.Any(i => i.Name == "IEnumerable")) {
			return named.TypeArguments[0];
		}
		return type;
	}

	string? TableFor(ITypeSymbol? type) {
		if (type == null) {
			return null;
		}
		if (_efEntities.TryGetValue(type.OriginalDefinition, out var ef)) {
			return ef;
		}
		foreach (var attribute in type.GetAttributes()) {
			if (attribute.AttributeClass?.Name is "TableNameAttribute" or "TableName" or "TableAttribute" or "Table" && attribute.ConstructorArguments.FirstOrDefault().Value is string name) {
				return _tables.TryGetValue(name, out var t) ? t.Name : null;
			}
		}
		return _tables.TryGetValue(type.Name, out var table) ? table.Name : null;
	}

	/// Table names in SQL text held in string literals and interpolated strings.
	void ScanSql(SemanticModel model, SyntaxNode decl, Node from, TreeResult result) {
		foreach (var node in decl.DescendantNodes()) {
			string? text = node switch {
				LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.StringLiteralExpression) && lit.Parent is not InterpolationSyntax => lit.Token.ValueText,
				InterpolatedStringExpressionSyntax interp => InterpolatedText(model, interp),
				_ => null,
			};
			if (text == null || text.Length < 8 || !LooksLikeSql.IsMatch(text)) {
				continue;
			}
			foreach (Match m in TableUse.Matches(text)) {
				if (!_tables.TryGetValue(m.Groups[2].Value, out var table)) {
					continue;
				}
				var verb = m.Groups[1].Value.ToLowerInvariant();
				result.TableUses.Add((from, table.Name, verb is not ("from" or "join"), EvidenceAt(node), text));
			}
		}
	}

	static string InterpolatedText(SemanticModel model, InterpolatedStringExpressionSyntax interp) {
		var parts = interp.Contents.Select(c => c switch {
			InterpolatedStringTextSyntax t => t.TextToken.ValueText,
			InterpolationSyntax { Expression: InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } } call } =>
				call.ArgumentList.Arguments[0].Expression.ToString().Split('.').Last(),
			InterpolationSyntax i => model.GetConstantValue(i.Expression) is { HasValue: true, Value: string s } ? s : "{}",
			_ => "",
		});
		return string.Concat(parts);
	}

	void Apply(List<TreeResult> results) {
		foreach (var part in results.SelectMany(r => r.Facts)) {
			if (!Classes.TryGetValue(part.Node, out var facts)) {
				Classes[part.Node] = part;
				continue;
			}
			facts.Fields += part.Fields;
			facts.Properties += part.Properties;
			facts.Methods.AddRange(part.Methods);
		}
		var seen = new HashSet<(Node, Node, string)>();
		foreach (var ((from, target, member), at) in results.SelectMany(r => r.MemberUses)) {
			if (seen.Add((from, target, member))) {
				MemberUses.Add(new MemberUse(from, target, member, at));
			}
		}

		var outside = new HashSet<(Node, string)>();
		foreach (var ((from, type), at) in results.SelectMany(r => r.OutsideUses)) {
			if (outside.Add((from, type))) {
				OutsideUses.Add(new OutsideUse(from, type, at));
			}
		}
		var exposed = new HashSet<(Node, string, string)>();
		foreach (var ((from, member, type), (target, at)) in results.SelectMany(r => r.Exposures)) {
			if (exposed.Add((from, member, type))) {
				Exposures.Add(new Exposure(from, member, type, target, at));
			}
		}

		foreach (var ((from, to), count) in results.SelectMany(r => r.Refs)) {
			_graph.AddEdge(from, to, "ref", count, samples: results.SelectMany(r => r.RefSamples.GetValueOrDefault((from, to)) ?? []));
		}

		ApplyMessages(results);
		ApplyTables(results);
	}

	void ApplyMessages(List<TreeResult> results) {
		var handlers = results.SelectMany(r => r.Handlers)
			.GroupBy(h => (h.Message, h.Kind), new MessageKeyComparer())
			.ToDictionary(g => g.Key, g => g.Select(h => h.Handler).Distinct().ToList(), new MessageKeyComparer());
		foreach (var (from, message, kind, at) in results.SelectMany(r => r.Sends)) {
			foreach (var handler in HandlersFor(handlers, message, kind) ?? []) {
				_graph.AddEdge(from, handler, kind, 1, message.Name, [at]);
			}
		}
	}

	/// Handlers for a message, trying its base types and interfaces when nothing handles the exact type.
	static List<Node>? HandlersFor(Dictionary<(INamedTypeSymbol, string), List<Node>> handlers, INamedTypeSymbol message, string kind) {
		var candidates = new List<INamedTypeSymbol> { message };
		for (var b = message.BaseType; b != null; b = b.BaseType) {
			candidates.Add(b.OriginalDefinition);
		}
		candidates.AddRange(message.AllInterfaces.Select(i => i.OriginalDefinition));
		foreach (var candidate in candidates) {
			if (handlers.TryGetValue((candidate, kind), out var list)) {
				return list;
			}
		}
		// Sent as an interface or base type: any handler of a type that implements it may run.
		var implementers = handlers
			.Where(h => h.Key.Item2 == kind && Implements(h.Key.Item1, message))
			.SelectMany(h => h.Value)
			.Distinct()
			.ToList();
		return implementers.Count > 0 ? implementers : null;
	}

	static bool Implements(INamedTypeSymbol type, INamedTypeSymbol baseOrInterface) {
		if (baseOrInterface.TypeKind == TypeKind.Interface) {
			return type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, baseOrInterface));
		}
		for (var b = type.BaseType; b != null; b = b.BaseType) {
			if (SymbolEqualityComparer.Default.Equals(b.OriginalDefinition, baseOrInterface)) {
				return true;
			}
		}
		return false;
	}

	class MessageKeyComparer : IEqualityComparer<(INamedTypeSymbol, string)> {
		public bool Equals((INamedTypeSymbol, string) x, (INamedTypeSymbol, string) y)
			=> SymbolEqualityComparer.Default.Equals(x.Item1, y.Item1) && x.Item2 == y.Item2;

		public int GetHashCode((INamedTypeSymbol, string) obj)
			=> HashCode.Combine(SymbolEqualityComparer.Default.GetHashCode(obj.Item1), obj.Item2);
	}

	/// Table nodes go under the module whose schema script creates them, otherwise
	/// under the module that writes them most, otherwise the one that reads them most.
	void ApplyTables(List<TreeResult> results) {
		var uses = results.SelectMany(r => r.TableUses).ToList();
		TableUses.AddRange(uses.Select(u => new TableUse(u.From, u.Table, u.Write, u.At, u.Sql)));
		var byTable = uses.GroupBy(u => u.Table, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

		foreach (var (_, (name, schemaGroup, view)) in _tables.OrderBy(t => t.Value.Name, StringComparer.Ordinal)) {
			var group = schemaGroup;
			if (group == null) {
				var list = byTable.GetValueOrDefault(name) ?? new();
				var owner = list.Where(u => u.Write).GroupBy(u => ModuleName(u.From)).OrderByDescending(g => g.Count()).FirstOrDefault()
					?? list.GroupBy(u => ModuleName(u.From)).OrderByDescending(g => g.Count()).FirstOrDefault();
				group = owner?.Key ?? "(unreferenced)";
			}
			var node = _graph.Leaf($"db/{group}/{name}", view ? "view" : "table");
			node.Loc = 40;
			Tables[name] = node;
		}
		foreach (var (from, table, write, at, _) in uses) {
			_graph.AddEdge(from, Tables[table], write ? "db-write" : "db-read", 1, table, [at]);
		}
	}

	Evidence EvidenceAt(SyntaxNode node) {
		var line = node.GetLocation().GetLineSpan().StartLinePosition.Line;
		var text = node.SyntaxTree.GetText();
		var code = line < text.Lines.Count ? text.Lines[line].ToString().Trim() : "";
		if (code.Length > 160) {
			code = code[..157] + "...";
		}
		return new Evidence(Path.GetRelativePath(_root, node.SyntaxTree.FilePath).Replace('\\', '/'), line + 1, code);
	}

	/// The folder name a table goes under: the module that uses it, flat. With one main project
	/// its modules keep their own names; others get the project in front.
	string ModuleName(Node node) {
		var parts = node.Path.Split('/');
		return parts.Length > 1 && _profile.Main.Length == 1 && parts[0] == _profile.Main[0] ? parts[1] : $"{parts[0]}-{(parts.Length > 1 ? parts[1] : "")}";
	}

	const string ImplicitUsings = """
		global using System;
		global using System.Collections.Generic;
		global using System.IO;
		global using System.Linq;
		global using System.Net.Http;
		global using System.Net.Http.Json;
		global using System.Threading;
		global using System.Threading.Tasks;
		global using Microsoft.AspNetCore.Builder;
		global using Microsoft.AspNetCore.Hosting;
		global using Microsoft.AspNetCore.Http;
		global using Microsoft.AspNetCore.Routing;
		global using Microsoft.Extensions.Configuration;
		global using Microsoft.Extensions.DependencyInjection;
		global using Microsoft.Extensions.Hosting;
		global using Microsoft.Extensions.Logging;
		""";
}
