#!/usr/bin/dotnet-run
#:sdk Microsoft.NET.Sdk
#:property TargetFramework=net10.0
#:property PublishAot=false
#:package Microsoft.CodeAnalysis.CSharp@4.12.0

// dry4cs — finds candidate duplicate C# code across files and directories
// using structural similarity analysis (Jaccard over normalized syntax trees).
//
// Usage:
//   dotnet scripts/dry4cs.cs -- [options] [file-or-directory ...]
//
// Options:
//   --threshold N   Minimum structural similarity score, default 0.82
//   --min-lines N   Minimum source lines in a candidate form, default 4
//   --min-nodes N   Minimum normalized syntax nodes, default 20
//   --format F      text or json, default text
//   --json          Same as --format json
//   --text          Same as --format text
//   --help          Show this help message

using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

const double DefaultThreshold = 0.82;
const int DefaultMinLines = 4;
const int DefaultMinNodes = 20;
const string DefaultFormat = "text";

var paths = new List<string>();
var threshold = DefaultThreshold;
var minLines = DefaultMinLines;
var minNodes = DefaultMinNodes;
var format = DefaultFormat;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i].ToLowerInvariant())
    {
        case "--help":
        case "-h":
            Console.WriteLine(Usage());
            return 0;

        case "--threshold":
            if (++i >= args.Length) { Console.Error.WriteLine("--threshold requires a value"); return 1; }
            if (!double.TryParse(args[i], out threshold)) { Console.Error.WriteLine($"Invalid threshold: {args[i]}"); return 1; }
            break;

        case "--min-lines":
            if (++i >= args.Length) { Console.Error.WriteLine("--min-lines requires a value"); return 1; }
            if (!int.TryParse(args[i], out minLines)) { Console.Error.WriteLine($"Invalid min-lines: {args[i]}"); return 1; }
            break;

        case "--min-nodes":
            if (++i >= args.Length) { Console.Error.WriteLine("--min-nodes requires a value"); return 1; }
            if (!int.TryParse(args[i], out minNodes)) { Console.Error.WriteLine($"Invalid min-nodes: {args[i]}"); return 1; }
            break;

        case "--format":
            if (++i >= args.Length) { Console.Error.WriteLine("--format requires a value"); return 1; }
            format = args[i].ToLowerInvariant();
            if (format is not ("text" or "json")) { Console.Error.WriteLine($"Unknown format: {format}"); return 1; }
            break;

        case "--json":
            format = "json";
            break;

        case "--text":
            format = "text";
            break;

        default:
            paths.Add(args[i]);
            break;
    }
}

if (paths.Count == 0)
    paths.Add("src");

var candidates = FindDuplicates(paths, threshold, minLines, minNodes);
Console.WriteLine(FormatOutput(candidates, format));
return 0;

// ---- helpers (top-level) ------------------------------------------------

static string Usage() => """
Usage: dry4cs [options] [file-or-directory ...]

Options:
  --threshold N   Minimum structural similarity score, default 0.82
  --min-lines N   Minimum source lines in a candidate form, default 4
  --min-nodes N   Minimum normalized syntax nodes, default 20
  --format F      text or json, default text
  --json          Same as --format json
  --text          Same as --format text
  --help          Show this help message
""";

static string FormatOutput(IReadOnlyList<DuplicateCandidate> candidates, string format)
{
    return format.ToLowerInvariant() switch
    {
        "json" => FormatJson(candidates),
        _ => FormatText(candidates)
    };
}

static string FormatText(IReadOnlyList<DuplicateCandidate> candidates)
{
    if (candidates.Count == 0)
        return "No duplicate candidates found.";

    var sb = new StringBuilder();
    for (var i = 0; i < candidates.Count; i++)
    {
        if (i > 0) sb.AppendLine();
        var c = candidates[i];
        sb.AppendLine($"DUPLICATE score={c.Score:F2}");
        sb.AppendLine($"  {c.Left.File}:{c.Left.StartLine}-{c.Left.EndLine}");
        sb.Append($"  {c.Right.File}:{c.Right.StartLine}-{c.Right.EndLine}");
    }
    return sb.ToString();
}

static string FormatJson(IReadOnlyList<DuplicateCandidate> candidates)
{
    var output = new
    {
        candidates = candidates.Select(c => new
        {
            score = c.Score,
            left = new { file = c.Left.File, start_line = c.Left.StartLine, end_line = c.Left.EndLine },
            right = new { file = c.Right.File, start_line = c.Right.StartLine, end_line = c.Right.EndLine },
            left_nodes = c.LeftNodes,
            right_nodes = c.RightNodes
        }).ToList()
    };

    return JsonSerializer.Serialize(output, new JsonSerializerOptions { WriteIndented = true });
}

static List<DuplicateCandidate> FindDuplicates(
    IReadOnlyList<string> paths,
    double threshold,
    int minLines,
    int minNodes)
{
    var files = GetFiles(paths).ToList();
    var entries = new List<FormEntry>();

    foreach (var file in files)
    {
        var text = File.ReadAllText(file);
        var tree = CSharpSyntaxTree.ParseText(text);

        foreach (var form in ExtractForms(tree))
        {
            var normalized = Normalize(form);
            var nodeCount = CountNodes(normalized);
            var fingerprints = ComputeFingerprints(normalized);
            var startLine = form.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            var endLine = form.GetLocation().GetLineSpan().EndLinePosition.Line + 1;

            if (endLine - startLine + 1 < minLines)
                continue;

            if (nodeCount < minNodes)
                continue;

            entries.Add(new FormEntry(
                file, startLine, endLine, nodeCount, normalized, fingerprints
            ));
        }
    }

    var candidates = new List<DuplicateCandidate>();

    for (var i = 0; i < entries.Count; i++)
    {
        for (var j = i + 1; j < entries.Count; j++)
        {
            var left = entries[i];
            var right = entries[j];

            if (left.File == right.File
                && left.StartLine == right.StartLine
                && left.EndLine == right.EndLine)
                continue;

            var intersection = left.Fingerprints.Intersect(right.Fingerprints).Count();
            var union = left.Fingerprints.Union(right.Fingerprints).Count();
            var score = union == 0 ? 0.0 : (double)intersection / union;

            if (score >= threshold)
            {
                candidates.Add(new DuplicateCandidate(
                    score,
                    new Location(left.File, left.StartLine, left.EndLine),
                    new Location(right.File, right.StartLine, right.EndLine),
                    left.NodeCount,
                    right.NodeCount
                ));
            }
        }
    }

    candidates.Sort((a, b) =>
    {
        var c = -b.Score.CompareTo(a.Score);
        if (c != 0) return c;
        c = string.Compare(a.Left.File, b.Left.File, StringComparison.Ordinal);
        if (c != 0) return c;
        c = a.Left.StartLine.CompareTo(b.Left.StartLine);
        if (c != 0) return c;
        c = string.Compare(a.Right.File, b.Right.File, StringComparison.Ordinal);
        if (c != 0) return c;
        return a.Right.StartLine.CompareTo(b.Right.StartLine);
    });

    return candidates;
}

static IEnumerable<string> GetFiles(IReadOnlyList<string> paths)
{
    foreach (var path in paths)
    {
        if (File.Exists(path) && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            yield return Path.GetFullPath(path);
        else if (Directory.Exists(path))
        {
            foreach (var file in Directory.EnumerateFiles(
                path, "*.cs", SearchOption.AllDirectories))
                yield return Path.GetFullPath(file);
        }
    }
}

static bool HasBody(SyntaxNode member) => member switch
{
    MethodDeclarationSyntax m => m.Body != null || m.ExpressionBody != null,
    ConstructorDeclarationSyntax c => c.Body != null || c.ExpressionBody != null,
    DestructorDeclarationSyntax d => d.Body != null || d.ExpressionBody != null,
    OperatorDeclarationSyntax o => o.Body != null || o.ExpressionBody != null,
    ConversionOperatorDeclarationSyntax c => c.Body != null || c.ExpressionBody != null,
    AccessorDeclarationSyntax a => a.Body != null || a.ExpressionBody != null,
    LocalFunctionStatementSyntax l => l.Body != null || l.ExpressionBody != null,
    _ => false
};

static IEnumerable<SyntaxNode> ExtractForms(SyntaxTree tree)
{
    return ExtractFormsFromNode(tree.GetRoot());
}

static IEnumerable<SyntaxNode> ExtractFormsFromNode(SyntaxNode node)
{
    foreach (var child in node.ChildNodes())
    {
        if (child is TypeDeclarationSyntax typeDecl)
        {
            foreach (var member in typeDecl.Members)
                if (HasBody(member))
                    yield return member;

            foreach (var nested in ExtractFormsFromNode(typeDecl))
                yield return nested;
        }

        if (child is LocalFunctionStatementSyntax lf && HasBody(lf))
            yield return lf;

        if (child is NamespaceDeclarationSyntax or FileScopedNamespaceDeclarationSyntax or CompilationUnitSyntax)
        {
            foreach (var nsMember in ExtractFormsFromNode(child))
                yield return nsMember;
        }
    }
}

static NormNode Normalize(SyntaxNode node)
{
    var children = node.ChildNodes().ToList();
    if (children.Count == 0)
        return NormalizeLeaf(node);

    return new NormList(
        node.Kind().ToString(),
        children.Select(Normalize).ToArray()
    );
}

static NormAtom NormalizeLeaf(SyntaxNode node)
{
    if (node is IdentifierNameSyntax or GenericNameSyntax)
        return new NormAtom(":id");

    if (node is PredefinedTypeSyntax)
        return new NormAtom(":type");

    if (node is LiteralExpressionSyntax)
        return new NormAtom(":literal");

    if (node is TypeOfExpressionSyntax)
        return new NormAtom(":typeof");

    if (node is SizeOfExpressionSyntax)
        return new NormAtom(":sizeof");

    return new NormAtom($":{node.Kind().ToString().ToLowerInvariant()}");
}

static int CountNodes(NormNode node)
{
    if (node is NormAtom) return 1;
    if (node is NormList list) return 1 + list.Children.Sum(CountNodes);
    return 1;
}

static HashSet<string> ComputeFingerprints(NormNode node)
{
    var set = new HashSet<string>();
    Walk(node);
    return set;

    void Walk(NormNode n)
    {
        set.Add(n.ToString());
        if (n is NormList { Children: { } ch })
            foreach (var child in ch)
                Walk(child);
    }
}

// ---- types ---------------------------------------------------------------

abstract record NormNode
{
    public abstract void Print(StringBuilder sb);
    public sealed override string ToString()
    {
        var sb = new StringBuilder();
        Print(sb);
        return sb.ToString();
    }
}

sealed record NormList(string Tag, NormNode[] Children) : NormNode
{
    public override void Print(StringBuilder sb)
    {
        sb.Append('(');
        sb.Append(Tag);
        foreach (var child in Children)
        {
            sb.Append(' ');
            child.Print(sb);
        }
        sb.Append(')');
    }
}

sealed record NormAtom(string Value) : NormNode
{
    public override void Print(StringBuilder sb) => sb.Append(Value);
}

sealed record FormEntry(
    string File,
    int StartLine,
    int EndLine,
    int NodeCount,
    NormNode Normalized,
    HashSet<string> Fingerprints
);

sealed record Location(string File, int StartLine, int EndLine);

sealed record DuplicateCandidate(
    double Score,
    Location Left,
    Location Right,
    int LeftNodes,
    int RightNodes
);
