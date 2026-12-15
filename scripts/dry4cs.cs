#!/usr/bin/dotnet-run
#:sdk Microsoft.NET.Sdk
#:property TargetFramework=net10.0
#:property PublishAot=false
#:package Microsoft.CodeAnalysis.CSharp@4.12.0
#:package Microsoft.Extensions.FileSystemGlobbing@9.0.0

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
//   --exclude GLOB  Leave files matching the glob out of the search (repeatable)
//   --affected-since REF
//                   Only report pairs with a side in a .cs file changed since the
//                   merge base of REF and HEAD (working tree included)
//   --fail-on-duplicates
//                   Exit 1 when any candidate is reported (default: report only, exit 0)
//   --help          Show this help message

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.FileSystemGlobbing;

const double DefaultThreshold = 0.82;
const int DefaultMinLines = 4;
const int DefaultMinNodes = 20;
const string DefaultFormat = "text";

var paths = new List<string>();
var threshold = DefaultThreshold;
var minLines = DefaultMinLines;
var minNodes = DefaultMinNodes;
var format = DefaultFormat;
var excludePatterns = new List<string>();
var affectedSince = (string?)null;
var failOnDuplicates = false;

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
            if (!double.TryParse(args[i], NumberStyles.Float, CultureInfo.InvariantCulture, out threshold)) { Console.Error.WriteLine($"Invalid threshold: {args[i]}"); return 1; }
            break;

        case "--min-lines":
            if (++i >= args.Length) { Console.Error.WriteLine("--min-lines requires a value"); return 1; }
            if (!int.TryParse(args[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out minLines)) { Console.Error.WriteLine($"Invalid min-lines: {args[i]}"); return 1; }
            break;

        case "--min-nodes":
            if (++i >= args.Length) { Console.Error.WriteLine("--min-nodes requires a value"); return 1; }
            if (!int.TryParse(args[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out minNodes)) { Console.Error.WriteLine($"Invalid min-nodes: {args[i]}"); return 1; }
            break;

        case "--format":
            if (++i >= args.Length) { Console.Error.WriteLine("--format requires a value"); return 1; }
            format = args[i].ToLowerInvariant();
            if (format is not ("text" or "json")) { Console.Error.WriteLine($"Unknown format: {format}"); return 1; }
            break;

        case "--exclude":
            if (++i >= args.Length) { Console.Error.WriteLine("--exclude requires a glob pattern"); return 1; }
            excludePatterns.Add(args[i]);
            break;

        case "--affected-since":
            if (++i >= args.Length) { Console.Error.WriteLine("--affected-since requires a git ref"); return 1; }
            affectedSince = args[i];
            break;

        case "--fail-on-duplicates":
            failOnDuplicates = true;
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
    paths.Add(".");

foreach (var path in paths)
{
    if (!File.Exists(path) && !Directory.Exists(path))
    {
        Console.Error.WriteLine($"Path not found: {path}");
        return 1;
    }
}

HashSet<string>? changedFiles = null;
if (affectedSince != null)
{
    changedFiles = GetChangedFiles(paths, affectedSince);
    if (changedFiles == null)
    {
        // Report-only by default: a missing ref (for example origin/main never fetched) must not
        // stop a push, so only --fail-on-duplicates turns this into a failure.
        Console.Error.WriteLine($"warning: could not work out the .cs files changed since '{affectedSince}'; no duplicate check was run.");
        return failOnDuplicates ? 1 : 0;
    }
    if (changedFiles.Count == 0)
    {
        Console.WriteLine($"No changed .cs files since {affectedSince}; nothing to compare.");
        return 0;
    }
}

var candidates = FindDuplicates(paths, excludePatterns, changedFiles, threshold, minLines, minNodes);
Console.WriteLine(FormatOutput(candidates, format));
return failOnDuplicates && candidates.Count > 0 ? 1 : 0;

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
  --exclude GLOB  Leave files matching the glob out of the search (repeatable)
  --affected-since REF
                  Only report pairs with a side in a .cs file changed since the
                  merge base of REF and HEAD (working tree included)
  --fail-on-duplicates
                  Exit 1 when any candidate is reported (default: report only, exit 0)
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

// Paths under the current directory are printed relative to it, others stay absolute.
static string DisplayPath(string fullPath)
{
    var relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), fullPath);
    return relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar) || Path.IsPathRooted(relative)
        ? fullPath
        : relative;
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
        sb.AppendLine($"DUPLICATE score={c.Score.ToString("F2", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"  {DisplayPath(c.Left.File)}:{c.Left.StartLine}-{c.Left.EndLine}");
        sb.Append($"  {DisplayPath(c.Right.File)}:{c.Right.StartLine}-{c.Right.EndLine}");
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
            left = new { file = DisplayPath(c.Left.File), start_line = c.Left.StartLine, end_line = c.Left.EndLine },
            right = new { file = DisplayPath(c.Right.File), start_line = c.Right.StartLine, end_line = c.Right.EndLine },
            left_nodes = c.LeftNodes,
            right_nodes = c.RightNodes
        }).ToList()
    };

    return JsonSerializer.Serialize(output, new JsonSerializerOptions { WriteIndented = true });
}

static List<DuplicateCandidate> FindDuplicates(
    IReadOnlyList<string> paths,
    IReadOnlyList<string> excludePatterns,
    HashSet<string>? changedFiles,
    double threshold,
    int minLines,
    int minNodes)
{
    var files = GetFiles(paths, excludePatterns).Distinct(StringComparer.Ordinal).ToList();
    var entries = new List<FormEntry>();
    // Fingerprint strings are interned to ints once, so pair comparison is a sorted-int merge.
    var fingerprintIds = new Dictionary<string, int>();

    foreach (var file in files)
    {
        var text = File.ReadAllText(file);
        var tree = CSharpSyntaxTree.ParseText(text);

        foreach (var form in ExtractForms(tree))
        {
            var normalized = Normalize(form);
            var nodeCount = CountNodes(normalized);
            var fingerprints = ComputeFingerprints(normalized)
                .Select(f =>
                {
                    if (!fingerprintIds.TryGetValue(f, out var id))
                        fingerprintIds[f] = id = fingerprintIds.Count;
                    return id;
                })
                .Order()
                .ToArray();
            var startLine = form.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            var endLine = form.GetLocation().GetLineSpan().EndLinePosition.Line + 1;

            if (endLine - startLine + 1 < minLines)
                continue;

            if (nodeCount < minNodes)
                continue;

            entries.Add(new FormEntry(
                file, startLine, endLine, form.Span.Start, form.Span.End, nodeCount, normalized, fingerprints
            ));
        }
    }

    var candidates = new List<DuplicateCandidate>();

    // Jaccard(A, B) <= min(|A|, |B|) / max(|A|, |B|), so with entries sorted by fingerprint
    // count, a pair whose smaller set is below threshold * larger set can never reach the
    // threshold, and neither can any later (larger) partner: stop scanning at that point.
    var order = Enumerable.Range(0, entries.Count)
        .OrderBy(k => entries[k].Fingerprints.Length)
        .ToArray();

    for (var a = 0; a < order.Length; a++)
    {
        for (var b = a + 1; b < order.Length; b++)
        {
            var first = entries[order[a]];
            var second = entries[order[b]];

            if (first.Fingerprints.Length < threshold * second.Fingerprints.Length - 1e-9)
                break;

            if (changedFiles != null
                && !changedFiles.Contains(first.File)
                && !changedFiles.Contains(second.File))
                continue;

            // Keep the original discovery order for the reported left/right sides.
            var (left, right) = order[a] < order[b] ? (first, second) : (second, first);

            // Same form seen twice, or a form against one nested inside it (a method and one of
            // its local functions): not a duplicate.
            if (left.File == right.File
                && (left.SpanStart <= right.SpanStart && right.SpanEnd <= left.SpanEnd
                    || right.SpanStart <= left.SpanStart && left.SpanEnd <= right.SpanEnd))
                continue;

            var small = first.Fingerprints;
            var large = second.Fingerprints;
            var intersection = 0;
            for (int x = 0, y = 0; x < small.Length && y < large.Length;)
            {
                if (small[x] == large[y]) { intersection++; x++; y++; }
                else if (small[x] < large[y]) x++;
                else y++;
            }
            var union = small.Length + large.Length - intersection;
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

// Exclude globs are matched against the path relative to the given directory, or to the
// current directory for a file given by name.
static IEnumerable<string> GetFiles(IReadOnlyList<string> paths, IReadOnlyList<string> excludePatterns)
{
    foreach (var path in paths)
    {
        if (File.Exists(path) && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            var excluded = new Matcher(StringComparison.OrdinalIgnoreCase);
            excluded.AddIncludePatterns(excludePatterns);
            if (!excluded.Match(Directory.GetCurrentDirectory(), Path.GetFullPath(path)).HasMatches)
                yield return Path.GetFullPath(path);
        }
        else if (Directory.Exists(path))
        {
            var matcher = new Matcher(StringComparison.OrdinalIgnoreCase);
            matcher.AddInclude("**/*.cs");
            matcher.AddExcludePatterns(excludePatterns);
            foreach (var file in matcher.GetResultsInFullPath(path).OrderBy(f => f, StringComparer.Ordinal))
                yield return Path.GetFullPath(file);
        }
    }
}

// .cs files changed between the merge base of gitRef and HEAD and the working tree
// (committed, staged, unstaged and untracked), as full paths. Null when git fails.
static HashSet<string>? GetChangedFiles(IReadOnlyList<string> paths, string gitRef)
{
    var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var dirs = paths
        .Select(p => Path.GetFullPath(Directory.Exists(p) ? p : Path.GetDirectoryName(Path.GetFullPath(p)) ?? "."))
        .Distinct(StringComparer.OrdinalIgnoreCase);

    foreach (var dir in dirs)
    {
        var (mbExit, mbOut, mbErr) = RunGit(dir, "merge-base", gitRef, "HEAD");
        if (mbExit != 0)
        {
            Console.Error.WriteLine($"git merge-base '{gitRef}' HEAD failed: {mbErr.Trim()}");
            return null;
        }

        // --relative keeps paths relative to dir, which avoids comparing a symlinked temp path
        // with the real path git reports for the repository root.
        var (diffExit, diffOut, diffErr) = RunGit(dir, "-c", "core.quotepath=false", "diff", "--name-only", "--relative", "--no-ext-diff", mbOut.Trim());
        if (diffExit != 0)
        {
            Console.Error.WriteLine($"git diff against '{gitRef}' failed: {diffErr.Trim()}");
            return null;
        }

        var (lsExit, lsOut, lsErr) = RunGit(dir, "-c", "core.quotepath=false", "ls-files", "--others", "--exclude-standard");
        if (lsExit != 0)
        {
            Console.Error.WriteLine($"git ls-files failed: {lsErr.Trim()}");
            return null;
        }

        foreach (var line in (diffOut + "\n" + lsOut).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = line.Trim();
            if (name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                result.Add(Path.GetFullPath(Path.Combine(dir, name)));
        }
    }

    return result;
}

static (int ExitCode, string Output, string Error) RunGit(string workingDirectory, params string[] args)
{
    var psi = new ProcessStartInfo
    {
        FileName = "git",
        WorkingDirectory = workingDirectory,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false
    };
    foreach (var a in args) psi.ArgumentList.Add(a);
    Process proc;
    try { proc = Process.Start(psi)!; }
    catch (System.ComponentModel.Win32Exception ex) { return (-1, "", $"cannot run git: {ex.Message}"); }
    using var _ = proc;
    // Read both streams while the process runs so a chatty process cannot fill a pipe and hang.
    var errTask = proc.StandardError.ReadToEndAsync();
    var output = proc.StandardOutput.ReadToEnd();
    proc.WaitForExit();
    return (proc.ExitCode, output, errTask.Result);
}

// A form is a member or local function with code to compare: a body, or an expression body.
// Properties and indexers with an expression body are forms themselves; with an accessor list
// each accessor (get, set, init, add, remove) is one.
static bool IsForm(SyntaxNode node) => node switch
{
    MethodDeclarationSyntax m => m.Body != null || m.ExpressionBody != null,
    ConstructorDeclarationSyntax c => c.Body != null || c.ExpressionBody != null,
    DestructorDeclarationSyntax d => d.Body != null || d.ExpressionBody != null,
    OperatorDeclarationSyntax o => o.Body != null || o.ExpressionBody != null,
    ConversionOperatorDeclarationSyntax c => c.Body != null || c.ExpressionBody != null,
    AccessorDeclarationSyntax a => a.Body != null || a.ExpressionBody != null,
    PropertyDeclarationSyntax p => p.ExpressionBody != null,
    IndexerDeclarationSyntax i => i.ExpressionBody != null,
    LocalFunctionStatementSyntax l => l.Body != null || l.ExpressionBody != null,
    _ => false
};

// Every form in the tree, in document order. Local functions are found wherever they sit: in
// method and accessor bodies (nested ones included), and as top-level statements.
static IEnumerable<SyntaxNode> ExtractForms(SyntaxTree tree)
{
    return tree.GetRoot().DescendantNodes().Where(IsForm);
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
    int SpanStart,
    int SpanEnd,
    int NodeCount,
    NormNode Normalized,
    int[] Fingerprints
);

sealed record Location(string File, int StartLine, int EndLine);

sealed record DuplicateCandidate(
    double Score,
    Location Left,
    Location Right,
    int LeftNodes,
    int RightNodes
);
