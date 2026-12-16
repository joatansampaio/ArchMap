namespace ArchMap;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// One method of a class, with what it touches inside its own class.
public class MethodFact {
	public string Name { get; init; } = "";
	public bool Public { get; init; }
	public bool Static { get; init; }
	public int Complexity { get; init; }
	public int Parameters { get; init; }
	public int Lines { get; init; }
	public Evidence At { get; init; } = new("", 0, "");
	/// Fields and properties of its own class it reads or writes.
	public HashSet<string> Touches { get; } = new(StringComparer.Ordinal);
	/// Other methods of its own class it calls.
	public HashSet<string> Calls { get; } = new(StringComparer.Ordinal);
}

/// What Roslyn says about one type: its shape, cohesion and complexity.
public class ClassFacts {
	public Node Node { get; init; } = null!;
	public string FullName { get; set; } = "";
	public bool Static { get; set; }
	public bool Abstract { get; set; }
	public bool Interface { get; set; }
	public bool Enum { get; set; }
	public bool Record { get; set; }
	public int Fields { get; set; }
	public int Properties { get; set; }
	public HashSet<string> PropertyNames { get; } = new(StringComparer.Ordinal);
	/// Depth of inheritance: base classes above it, not counting object.
	public int Inheritance { get; set; }
	public string? BaseType { get; set; }
	public List<MethodFact> Methods { get; } = new();

	/// No methods of its own beyond constructors and object overrides: it carries data, and its logic lives elsewhere.
	public bool IsData => !Interface && !Static && !Methods.Any(m => !ObjectOverrides.Contains(m.Name));

	/// Sum of the cyclomatic complexity of its methods (weighted methods per class).
	public int Wmc => Methods.Sum(m => m.Complexity);

	public int MaxComplexity => Methods.Count == 0 ? 0 : Methods.Max(m => m.Complexity);

	public int MaxParameters => Methods.Count == 0 ? 0 : Methods.Max(m => m.Parameters);

	static readonly HashSet<string> ObjectOverrides = ["ToString", "Equals", "GetHashCode", "Deconstruct", "PrintMembers", "<Clone>$"];

	/// LCOM4: groups of methods that share no field and call no method of another group.
	/// 1 means one cohesive job; 3 or more usually means several classes in one.
	public int? Lcom4 => MethodGroups?.Count;

	/// The groups of instance methods that share no field and do not call each other (LCOM4).
	/// Each group is a candidate class to extract.
	public List<List<MethodFact>>? MethodGroups {
		get {
			if (Static || Interface || Enum) {
				return null;
			}
			var methods = Methods.Where(m => !m.Static && !ObjectOverrides.Contains(m.Name)).ToList();
			if (methods.Count < 2) {
				return methods.Select(m => new List<MethodFact> { m }).ToList();
			}
			var parent = Enumerable.Range(0, methods.Count).ToArray();
			int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);
			void Union(int a, int b) => parent[Find(a)] = Find(b);
			var byName = methods.Select((m, i) => (m.Name, i)).GroupBy(x => x.Name).ToDictionary(g => g.Key, g => g.Select(x => x.i).ToList());
			var byMember = new Dictionary<string, int>(StringComparer.Ordinal);
			for (var i = 0; i < methods.Count; i++) {
				foreach (var member in methods[i].Touches) {
					if (byMember.TryGetValue(member, out var other)) {
						Union(i, other);
					} else {
						byMember[member] = i;
					}
				}
				foreach (var call in methods[i].Calls) {
					foreach (var j in byName.GetValueOrDefault(call) ?? []) {
						Union(i, j);
					}
				}
				// Overloads are one job.
				foreach (var j in byName[methods[i].Name]) {
					Union(i, j);
				}
			}
			return Enumerable.Range(0, methods.Count).GroupBy(Find).Select(g => g.Select(i => methods[i]).ToList()).ToList();
		}
	}

	/// Collects the facts of one declaration. Partial classes call this once per part.
	public static void Collect(ClassFacts facts, SemanticModel model, SyntaxNode decl, INamedTypeSymbol self, Func<SyntaxNode, Evidence> evidenceAt) {
		facts.FullName = self.OriginalDefinition.ToDisplayString();
		facts.Static = self.IsStatic;
		facts.Abstract = self.IsAbstract && self.TypeKind != TypeKind.Interface;
		facts.Interface = self.TypeKind == TypeKind.Interface;
		facts.Enum = self.TypeKind == TypeKind.Enum;
		facts.Record = self.IsRecord;
		var depth = 0;
		for (var b = self.BaseType; b != null && b.SpecialType != SpecialType.System_Object && b.SpecialType != SpecialType.System_ValueType; b = b.BaseType) {
			depth++;
		}
		facts.Inheritance = depth;
		for (var b = self.BaseType; b != null && b.SpecialType != SpecialType.System_Object; b = b.BaseType) {
			foreach (var property in b.GetMembers().OfType<IPropertySymbol>()) {
				facts.PropertyNames.Add(property.Name);
			}
		}
		if (self.BaseType is { SpecialType: not SpecialType.System_Object and not SpecialType.System_ValueType } baseType) {
			facts.BaseType = baseType.OriginalDefinition.ToDisplayString();
		}
		if (decl is not TypeDeclarationSyntax type) {
			return;
		}
		foreach (var member in type.Members) {
			switch (member) {
				case FieldDeclarationSyntax field when !field.Modifiers.Any(SyntaxKind.ConstKeyword):
					facts.Fields += field.Declaration.Variables.Count;
					break;
				case PropertyDeclarationSyntax property:
					facts.Properties++;
					facts.PropertyNames.Add(property.Identifier.Text);
					break;
				case MethodDeclarationSyntax method:
					facts.Methods.Add(MethodFor(model, method, self, evidenceAt));
					break;
			}
		}
		if (type is RecordDeclarationSyntax { ParameterList: { } parameters }) {
			facts.Properties += parameters.Parameters.Count;
		}
	}

	static MethodFact MethodFor(SemanticModel model, MethodDeclarationSyntax method, INamedTypeSymbol self, Func<SyntaxNode, Evidence> evidenceAt) {
		var span = method.GetLocation().GetLineSpan();
		var fact = new MethodFact {
			Name = method.Identifier.Text,
			Public = method.Modifiers.Any(SyntaxKind.PublicKeyword) || self.TypeKind == TypeKind.Interface,
			Static = method.Modifiers.Any(SyntaxKind.StaticKeyword),
			Complexity = Complexity(method),
			Parameters = method.ParameterList.Parameters.Count,
			Lines = span.EndLinePosition.Line - span.StartLinePosition.Line + 1,
			At = evidenceAt(method),
		};
		var body = (SyntaxNode?)method.Body ?? method.ExpressionBody;
		if (body == null) {
			return fact;
		}
		foreach (var name in body.DescendantNodes().OfType<SimpleNameSyntax>()) {
			var symbol = model.GetSymbolInfo(name).Symbol;
			if (symbol == null || !SymbolEqualityComparer.Default.Equals(symbol.ContainingType?.OriginalDefinition, self.OriginalDefinition)) {
				continue;
			}
			switch (symbol) {
				case IFieldSymbol { IsConst: false } or IPropertySymbol:
					fact.Touches.Add(symbol.Name);
					break;
				case IMethodSymbol { MethodKind: MethodKind.Ordinary }:
					fact.Calls.Add(symbol.Name);
					break;
			}
		}
		return fact;
	}

	/// Cyclomatic complexity: 1 plus one for each branch.
	static int Complexity(MethodDeclarationSyntax method) {
		var count = 1;
		foreach (var node in method.DescendantNodes()) {
			switch (node.Kind()) {
				case SyntaxKind.IfStatement:
				case SyntaxKind.WhileStatement:
				case SyntaxKind.ForStatement:
				case SyntaxKind.ForEachStatement:
				case SyntaxKind.DoStatement:
				case SyntaxKind.CaseSwitchLabel:
				case SyntaxKind.CasePatternSwitchLabel:
				case SyntaxKind.SwitchExpressionArm:
				case SyntaxKind.CatchClause:
				case SyntaxKind.ConditionalExpression:
				case SyntaxKind.LogicalAndExpression:
				case SyntaxKind.LogicalOrExpression:
				case SyntaxKind.CoalesceExpression:
					count++;
					break;
			}
		}
		return count;
	}
}

/// One read or write of a table: where, and for SQL the statement text.
public record TableUse(Node From, string Table, bool Write, Evidence At, string? Sql);

/// One use of a type, or of one of its members, from another type.
public record MemberUse(Node From, Node Target, string Member, Evidence At);

/// A use of a type that is not on the map (System, a package), by its full name, with the first place.
public record OutsideUse(Node From, string Type, Evidence At);

/// A type that shows in a class's surface: a public or protected signature, a base type or
/// interface, a generic argument there, or a serialized property. Target is set when the type is on the map.
public record Exposure(Node From, string Member, string Type, Node? Target, Evidence At);
