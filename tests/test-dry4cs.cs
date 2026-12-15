#!/usr/bin/dotnet-run
#:sdk Microsoft.NET.Sdk
#:property TargetFramework=net10.0
#:property PublishAot=false

// Tests for scripts/dry4cs.cs
// Usage: dotnet tests/test-dry4cs.cs --

using System.Diagnostics;
using System.Text.Json;

var passed = 0;
var failed = 0;

Run("reports identical structural duplicates with score 1.0", () =>
{
    var dir = PrepDir();
    try
    {
        WriteCs(dir, "left.cs", """
class A {
    int SimpleA(int a, int b) {
        return a + b;
    }
}
""");
        WriteCs(dir, "right.cs", """
class B {
    int SimpleB(int x, int y) {
        return x + y;
    }
}
""");
        var (exit, stdout) = RunScript("--threshold", "0.99", "--min-lines", "1", "--min-nodes", "1", dir);
        AssertExit(0, exit);
        AssertContains("DUPLICATE score=1.00", stdout);
        AssertContains("left.cs:", stdout);
        AssertContains("right.cs:", stdout);
    }
    finally { TryDeleteDir(dir); }
});

Run("reports fuzzy structural duplicates at lower threshold", () =>
{
    var dir = PrepDir();
    try
    {
        WriteCs(dir, "code.cs", """
using System;
using System.Linq;
class Service {
    public object InvoiceSummary(List<int> orders) {
        var paid = orders.Where(o => o > 0).ToList();
        var sorted = paid.OrderBy(o => o).ToList();
        var amounts = sorted.Select(o => o * 2).ToList();
        return new { Count = sorted.Count, Total = amounts.Sum() };
    }
    public object ReceiptSummary(List<int> rows) {
        var closed = rows.Where(r => r > 0).ToList();
        var ordered = closed.OrderBy(r => r).ToList();
        var amounts = ordered.Select(r => r * 3).ToList();
        var flagged = ordered.Where(r => r < 0).ToList();
        return new { Count = ordered.Count, Total = amounts.Sum() };
    }
}
""");
        var (exit, stdout) = RunScript("--threshold", "0.70", "--min-lines", "3", "--min-nodes", "10", dir);
        AssertExit(0, exit);
        AssertContains("DUPLICATE", stdout);
    }
    finally { TryDeleteDir(dir); }
});

Run("filters forms below min-lines", () =>
{
    var dir = PrepDir();
    try
    {
        WriteCs(dir, "one.cs", "class C { int A(int x) => x + 1; int B(int y) => y + 2; }");
        var (exit, stdout) = RunScript("--threshold", "0.5", "--min-lines", "10", "--min-nodes", "1", dir);
        AssertExit(0, exit);
        AssertEq("No duplicate candidates found.", stdout.Trim());
    }
    finally { TryDeleteDir(dir); }
});

Run("filters forms below min-nodes", () =>
{
    var dir = PrepDir();
    try
    {
        WriteCs(dir, "one.cs", "class C { int A(int x) => x; }");
        var (exit, stdout) = RunScript("--threshold", "0.5", "--min-lines", "1", "--min-nodes", "999", dir);
        AssertExit(0, exit);
        AssertEq("No duplicate candidates found.", stdout.Trim());
    }
    finally { TryDeleteDir(dir); }
});

Run("outputs JSON with --json flag", () =>
{
    var dir = PrepDir();
    try
    {
        WriteCs(dir, "pair.cs", """
class C {
    void A() { var x = 1; var y = 2; }
    void B() { var a = 3; var b = 4; }
}
""");
        var (exit, stdout) = RunScript("--json", "--threshold", "0.99", "--min-lines", "1", "--min-nodes", "1", dir);
        AssertExit(0, exit);
        var doc = JsonDocument.Parse(stdout);
        AssertEq(1, doc.RootElement.GetProperty("candidates").GetArrayLength());
    }
    finally { TryDeleteDir(dir); }
});

Run("handles empty directories without error", () =>
{
    var dir = PrepDir();
    try
    {
        var (exit, stdout) = RunScript(dir);
        AssertExit(0, exit);
        AssertEq("No duplicate candidates found.", stdout.Trim());
    }
    finally { TryDeleteDir(dir); }
});

Run("exits with 1 on invalid threshold", () =>
{
    var (exit, _) = RunScript("--threshold", "not-a-number");
    AssertExit(1, exit);
});

const string DupA = """
class A {
    int SimpleA(int a, int b) {
        return a + b;
    }
}
""";
const string DupB = """
class B {
    int SimpleB(int x, int y) {
        return x + y;
    }
}
""";
string[] Loose = ["--threshold", "0.99", "--min-lines", "1", "--min-nodes", "1"];

Run("exits 0 when duplicates are found by default", () =>
{
    var dir = PrepDir();
    try
    {
        WriteCs(dir, "left.cs", DupA);
        WriteCs(dir, "right.cs", DupB);
        var (exit, stdout) = RunScript([.. Loose, dir]);
        AssertExit(0, exit);
        AssertContains("DUPLICATE", stdout);
    }
    finally { TryDeleteDir(dir); }
});

Run("--fail-on-duplicates exits 1 when a candidate is reported", () =>
{
    var dir = PrepDir();
    try
    {
        WriteCs(dir, "left.cs", DupA);
        WriteCs(dir, "right.cs", DupB);
        var (exit, stdout) = RunScript([.. Loose, "--fail-on-duplicates", dir]);
        AssertExit(1, exit);
        AssertContains("DUPLICATE", stdout);
    }
    finally { TryDeleteDir(dir); }
});

Run("--fail-on-duplicates exits 0 when nothing is reported", () =>
{
    var dir = PrepDir();
    try
    {
        WriteCs(dir, "left.cs", DupA);
        var (exit, _) = RunScript([.. Loose, "--fail-on-duplicates", dir]);
        AssertExit(0, exit);
    }
    finally { TryDeleteDir(dir); }
});

Run("--exclude leaves matching files out of the search", () =>
{
    var dir = PrepDir();
    try
    {
        WriteCs(dir, "left.cs", DupA);
        Directory.CreateDirectory(Path.Combine(dir, "Migrations"));
        WriteCs(dir, "Migrations/right.cs", DupB);
        var (_, all) = RunScript([.. Loose, dir]);
        AssertContains("DUPLICATE", all);
        var (exit, stdout) = RunScript([.. Loose, "--exclude", "**/Migrations/**", dir]);
        AssertExit(0, exit);
        AssertEq("No duplicate candidates found.", stdout.Trim());
    }
    finally { TryDeleteDir(dir); }
});

Run("--exclude is repeatable", () =>
{
    var dir = PrepDir();
    try
    {
        WriteCs(dir, "left.cs", DupA);
        WriteCs(dir, "right.cs", DupB);
        WriteCs(dir, "third.cs", DupB);
        var (_, stdout) = RunScript([.. Loose, "--exclude", "**/right.cs", "--exclude", "**/third.cs", dir]);
        AssertEq("No duplicate candidates found.", stdout.Trim());
    }
    finally { TryDeleteDir(dir); }
});

Run("--affected-since reports only pairs touching a changed file", () =>
{
    var dir = PrepDir();
    try
    {
        Git(dir, "init", "-q", "-b", "main");
        WriteCs(dir, "left.cs", DupA);
        WriteCs(dir, "right.cs", DupB);
        Git(dir, "add", "-A");
        Git(dir, "commit", "-q", "-m", "base");
        // Unchanged duplicates are not reported.
        var (_, none) = RunScript([.. Loose, "--affected-since", "HEAD", dir]);
        AssertContains("No changed .cs files", none);

        // A new file duplicating an existing one pairs with it; the old pair stays out.
        WriteCs(dir, "added.cs", DupB.Replace("class B", "class C"));
        var (exit, stdout) = RunScript([.. Loose, "--affected-since", "HEAD", dir]);
        AssertExit(0, exit);
        AssertContains("added.cs", stdout);
        AssertEq(2, stdout.Split("DUPLICATE").Length - 1);
        var (_, full) = RunScript([.. Loose, dir]);
        AssertEq(3, full.Split("DUPLICATE").Length - 1);
    }
    finally { TryDeleteDir(dir); }
});

Run("--affected-since uses the merge base and sees committed changes", () =>
{
    var dir = PrepDir();
    try
    {
        Git(dir, "init", "-q", "-b", "main");
        WriteCs(dir, "left.cs", DupA);
        Git(dir, "add", "-A");
        Git(dir, "commit", "-q", "-m", "base");
        Git(dir, "checkout", "-q", "-b", "feature");
        WriteCs(dir, "right.cs", DupB);
        Git(dir, "add", "-A");
        Git(dir, "commit", "-q", "-m", "feature");
        // main moves on with an unrelated change that must not count as ours.
        Git(dir, "checkout", "-q", "main");
        WriteCs(dir, "other.cs", "class O { }");
        Git(dir, "add", "-A");
        Git(dir, "commit", "-q", "-m", "main moves");
        Git(dir, "checkout", "-q", "feature");
        var (exit, stdout) = RunScript([.. Loose, "--affected-since", "main", dir]);
        AssertExit(0, exit);
        AssertContains("DUPLICATE", stdout);
        AssertContains("right.cs", stdout);
    }
    finally { TryDeleteDir(dir); }
});

Run("--affected-since with no changed .cs file prints a note and exits 0", () =>
{
    var dir = PrepDir();
    try
    {
        Git(dir, "init", "-q", "-b", "main");
        WriteCs(dir, "left.cs", DupA);
        WriteCs(dir, "right.cs", DupB);
        Git(dir, "add", "-A");
        Git(dir, "commit", "-q", "-m", "base");
        File.WriteAllText(Path.Combine(dir, "notes.txt"), "not C#");
        var (exit, stdout) = RunScript([.. Loose, "--fail-on-duplicates", "--affected-since", "HEAD", dir]);
        AssertExit(0, exit);
        AssertContains("No changed .cs files", stdout);
    }
    finally { TryDeleteDir(dir); }
});

Run("--affected-since with an unresolvable ref warns on stderr and exits 0", () =>
{
    var dir = PrepDir();
    try
    {
        Git(dir, "init", "-q", "-b", "main");
        WriteCs(dir, "left.cs", DupA);
        WriteCs(dir, "right.cs", DupB);
        Git(dir, "add", "-A");
        Git(dir, "commit", "-q", "-m", "base");
        var (exit, stdout, stderr) = RunScriptFull(null, null, [.. Loose, "--affected-since", "origin/doesnotexist", dir]);
        AssertExit(0, exit);
        AssertContains("warning:", stderr);
        AssertContains("origin/doesnotexist", stderr);
        AssertEq("", stdout.Trim());
    }
    finally { TryDeleteDir(dir); }
});

Run("--affected-since with an unresolvable ref exits 1 under --fail-on-duplicates", () =>
{
    var dir = PrepDir();
    try
    {
        Git(dir, "init", "-q", "-b", "main");
        WriteCs(dir, "left.cs", DupA);
        Git(dir, "add", "-A");
        Git(dir, "commit", "-q", "-m", "base");
        var (exit, _, stderr) = RunScriptFull(null, null, [.. Loose, "--fail-on-duplicates", "--affected-since", "no-such-ref", dir]);
        AssertExit(1, exit);
        AssertContains("warning:", stderr);
    }
    finally { TryDeleteDir(dir); }
});

Run("--affected-since outside a git repository warns and exits 0", () =>
{
    var dir = PrepDir();
    try
    {
        WriteCs(dir, "left.cs", DupA);
        var (exit, _, stderr) = RunScriptFull(null, new() { ["GIT_CEILING_DIRECTORIES"] = Path.GetTempPath() }, [.. Loose, "--affected-since", "HEAD", dir]);
        AssertExit(0, exit);
        AssertContains("warning:", stderr);
    }
    finally { TryDeleteDir(dir); }
});

Run("size pre-filter keeps a pair near the threshold and drops a dissimilar one", () =>
{
    var dir = PrepDir();
    try
    {
        // Same shape, the second has one extra statement: a close pair that must survive.
        WriteCs(dir, "close.cs", """
class K {
    object P(List<int> a) {
        var x = a.Where(o => o > 0).ToList();
        var y = x.OrderBy(o => o).ToList();
        var z = y.Select(o => o * 2).ToList();
        return z;
    }
    object Q(List<int> b) {
        var x = b.Where(o => o > 0).ToList();
        var y = x.OrderBy(o => o).ToList();
        var z = y.Select(o => o * 2).ToList();
        var w = z.Where(o => o < 0).ToList();
        return z;
    }
    void Big() {
        for (var i = 0; i < 10; i++) { if (i % 2 == 0) { Console.WriteLine(i); } else { try { Do(i); } catch { throw; } } }
        while (true) { switch (1) { case 1: break; default: continue; } }
        foreach (var q in new[] { 1, 2, 3 }) { lock (this) { Do(q); } }
    }
}
""");
        var (exit, stdout) = RunScript("--threshold", "0.70", "--min-lines", "3", "--min-nodes", "10", dir);
        AssertExit(0, exit);
        AssertEq(1, stdout.Split("DUPLICATE").Length - 1);
    }
    finally { TryDeleteDir(dir); }
});

Run("a pair exactly at the threshold is reported", () =>
{
    var dir = PrepDir();
    try
    {
        WriteCs(dir, "close.cs", """
class K {
    object P(List<int> a) {
        var x = a.Where(o => o > 0).ToList();
        var y = x.OrderBy(o => o).ToList();
        return y;
    }
    object Q(List<int> b) {
        var x = b.Where(o => o > 0).ToList();
        var y = x.OrderBy(o => o).ToList();
        var w = y.Select(o => o * 2).ToList();
        var v = w.Where(o => o < 0).ToList();
        return v;
    }
}
""");
        var (_, json) = RunScript("--json", "--threshold", "0.3", "--min-lines", "3", "--min-nodes", "10", dir);
        var score = JsonDocument.Parse(json).RootElement.GetProperty("candidates")[0].GetProperty("score").GetDouble();
        AssertEq(true, score < 1.0 && score > 0.3, $"unexpected score {score}");
        var (exit, stdout) = RunScript("--threshold", score.ToString("R", System.Globalization.CultureInfo.InvariantCulture), "--min-lines", "3", "--min-nodes", "10", dir);
        AssertExit(0, exit);
        AssertContains("DUPLICATE", stdout);
    }
    finally { TryDeleteDir(dir); }
});

Run("--affected-since matches non-ASCII file names", () =>
{
    var dir = PrepDir();
    try
    {
        Git(dir, "init", "-q", "-b", "main");
        WriteCs(dir, "left.cs", DupA);
        Git(dir, "add", "-A");
        Git(dir, "commit", "-q", "-m", "base");
        WriteCs(dir, "r\u00e9sum\u00e9.cs", DupB);
        var (exit, stdout) = RunScript([.. Loose, "--affected-since", "HEAD", dir]);
        AssertExit(0, exit);
        AssertContains("DUPLICATE", stdout);
        AssertContains("r\u00e9sum\u00e9.cs", stdout);
    }
    finally { TryDeleteDir(dir); }
});

Run("paths under the current directory are printed relative, others absolute", () =>
{
    var inside = Path.Combine(Directory.GetCurrentDirectory(), $"dry4cs-rel-{Guid.NewGuid():N}");
    var outside = PrepDir();
    try
    {
        Directory.CreateDirectory(inside);
        foreach (var d in new[] { inside, outside })
        {
            WriteCs(d, "left.cs", DupA);
            WriteCs(d, "right.cs", DupB);
        }
        var (_, text) = RunScript([.. Loose, inside]);
        AssertContains($"  {Path.GetFileName(inside)}{Path.DirectorySeparatorChar}left.cs:", text);
        var (_, json) = RunScript([.. Loose, "--json", inside]);
        var file = JsonDocument.Parse(json).RootElement.GetProperty("candidates")[0].GetProperty("left").GetProperty("file").GetString()!;
        AssertEq(false, Path.IsPathRooted(file));
        var (_, abs) = RunScript([.. Loose, outside]);
        AssertContains($"  {Path.GetFullPath(outside)}", abs);
    }
    finally { TryDeleteDir(inside); TryDeleteDir(outside); }
});

Run("a path that does not exist is an error", () =>
{
    var dir = PrepDir();
    try
    {
        var missing = Path.Combine(dir, "Prodcut");
        var (exit, stdout, stderr) = RunScriptFull(null, null, [.. Loose, missing]);
        AssertExit(1, exit);
        AssertContains("Path not found", stderr);
        AssertEq("", stdout.Trim());
        // One good path does not hide a bad one.
        var (exit2, _, _) = RunScriptFull(null, null, [.. Loose, dir, missing]);
        AssertExit(1, exit2);
    }
    finally { TryDeleteDir(dir); }
});

Run("without a path the current directory is searched", () =>
{
    var dir = PrepDir();
    try
    {
        Directory.CreateDirectory(Path.Combine(dir, "Src"));
        WriteCs(Path.Combine(dir, "Src"), "left.cs", DupA);
        WriteCs(Path.Combine(dir, "Src"), "right.cs", DupB);
        var (exit, stdout, _) = RunScriptFull(dir, null, Loose);
        AssertExit(0, exit);
        AssertContains($"Src{Path.DirectorySeparatorChar}left.cs:", stdout);
        AssertContains($"Src{Path.DirectorySeparatorChar}right.cs:", stdout);
    }
    finally { TryDeleteDir(dir); }
});

Run("a file reachable through two arguments is compared once", () =>
{
    var dir = PrepDir();
    try
    {
        WriteCs(dir, "left.cs", DupA);
        WriteCs(dir, "right.cs", DupB);
        var (_, stdout) = RunScript([.. Loose, dir, Path.Combine(dir, "left.cs")]);
        AssertEq(1, stdout.Split("DUPLICATE").Length - 1);
    }
    finally { TryDeleteDir(dir); }
});

Run("--threshold and the printed score ignore the current culture", () =>
{
    var dir = PrepDir();
    try
    {
        WriteCs(dir, "close.cs", """
class K {
    object P(List<int> a) {
        var x = a.Where(o => o > 0).ToList();
        var y = x.OrderBy(o => o).ToList();
        return y;
    }
    object Q(List<int> b) {
        var x = b.Where(o => o > 0).ToList();
        var y = x.OrderBy(o => o).ToList();
        var w = y.Select(o => o * 2).ToList();
        var v = w.Where(o => o < 0).ToList();
        return v;
    }
}
""");
        var french = new Dictionary<string, string>
        {
            ["LC_ALL"] = "fr_FR.UTF-8",
            ["LANG"] = "fr_FR.UTF-8",
            ["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "0"
        };
        var (exit, stdout, stderr) = RunScriptFull(null, french, "--threshold", "0.3", "--min-lines", "3", "--min-nodes", "10", dir);
        AssertExit(0, exit);
        AssertContains("DUPLICATE", stdout);
        var scoreLine = stdout.Split('\n')[0].Trim();
        AssertEq(true, System.Text.RegularExpressions.Regex.IsMatch(scoreLine, @"^DUPLICATE score=\d\.\d\d$"), $"score printed as '{scoreLine}' ({stderr})");
    }
    finally { TryDeleteDir(dir); }
});

Run("identical property accessors are compared", () =>
{
    var dir = PrepDir();
    try
    {
        WriteCs(dir, "props.cs", "class P {\n    int A {\n        get {\n            var t = f1 + 1;\n            return t;\n        }\n    }\n    int B {\n        get {\n            var u = f2 + 1;\n            return u;\n        }\n    }\n}\n");
        var (exit, stdout) = RunScript([.. Loose, dir]);
        AssertExit(0, exit);
        AssertEq(1, stdout.Split("DUPLICATE").Length - 1);
        AssertContains("props.cs:3-6", stdout);
        AssertContains("props.cs:9-12", stdout);
    }
    finally { TryDeleteDir(dir); }
});

Run("expression-bodied properties and indexers are compared", () =>
{
    var dir = PrepDir();
    try
    {
        WriteCs(dir, "props.cs", "class P {\n    int A => f1 * 2 + 1;\n    int B => f2 * 3 + 4;\n    int this[int i] => i * 2 + 1;\n    int this[long j] => j * 5 + 6;\n}\n");
        var (_, stdout) = RunScript([.. Loose, dir]);
        // A and B pair up, and so do the two indexers.
        AssertEq(2, stdout.Split("DUPLICATE").Length - 1);
        AssertContains("props.cs:2-2", stdout);
        AssertContains("props.cs:3-3", stdout);
        AssertContains("props.cs:4-4", stdout);
        AssertContains("props.cs:5-5", stdout);
    }
    finally { TryDeleteDir(dir); }
});

Run("indexer and event accessors are compared", () =>
{
    var dir = PrepDir();
    try
    {
        WriteCs(dir, "acc.cs", "class P {\n    int this[int i] {\n        get { var t = i + 1; return t; }\n        set { f1 = value + i; }\n    }\n    int this[long j] {\n        get { var u = j + 1; return u; }\n        set { f2 = value + j; }\n    }\n    event System.EventHandler E {\n        add { h += value; }\n        remove { h -= value; }\n    }\n    event System.EventHandler F {\n        add { g += value; }\n        remove { g -= value; }\n    }\n}\n");
        var (_, stdout) = RunScript([.. Loose, dir]);
        AssertContains("acc.cs:3-3", stdout);
        AssertContains("acc.cs:7-7", stdout);
        AssertContains("acc.cs:11-11", stdout);
        AssertContains("acc.cs:15-15", stdout);
        AssertContains("acc.cs:12-12", stdout);
        AssertContains("acc.cs:16-16", stdout);
    }
    finally { TryDeleteDir(dir); }
});

Run("local functions, nested ones included, are compared", () =>
{
    var dir = PrepDir();
    try
    {
        // Methods differ in shape (M has an extra statement) so only the local functions pair up.
        WriteCs(dir, "local.cs", """
class L {
    void M(int n) {
        Console.WriteLine(n);
        void Outer(int a) {
            void Inner(int b) {
                var t = b + 1;
                Console.WriteLine(t * 2);
            }
            Inner(a);
        }
        Outer(n);
    }
    void N(int n) {
        void Other(int c) {
            var t = c + 1;
            Console.WriteLine(t * 2);
        }
        Other(n);
    }
}
""");
        var (_, stdout) = RunScript([.. Loose, dir]);
        AssertContains("local.cs:5-8", stdout);
        AssertContains("local.cs:14-17", stdout);
    }
    finally { TryDeleteDir(dir); }
});

Run("top-level local functions are compared", () =>
{
    var dir = PrepDir();
    try
    {
        WriteCs(dir, "top.cs", "System.Console.WriteLine(1);\nint Twice(int x)\n{\n    var y = x * 2;\n    return y;\n}\nint Thrice(int z)\n{\n    var w = z * 2;\n    return w;\n}\n");
        var (_, stdout) = RunScript([.. Loose, dir]);
        AssertEq(1, stdout.Split("DUPLICATE").Length - 1);
        AssertContains("top.cs:2-6", stdout);
        AssertContains("top.cs:7-11", stdout);
    }
    finally { TryDeleteDir(dir); }
});

Run("a method is not reported against a local function it contains", () =>
{
    var dir = PrepDir();
    try
    {
        // The local function is nearly the whole method, so the pair would score high.
        WriteCs(dir, "inside.cs", """
class L {
    void M(int n) {
        void Local(int a) {
            var t = a + 1;
            Console.WriteLine(t * 2);
            Console.WriteLine(t * 3);
            Console.WriteLine(t * 4);
        }
        Local(n);
    }
}
""");
        var (exit, stdout) = RunScript("--threshold", "0.5", "--min-lines", "1", "--min-nodes", "1", dir);
        AssertExit(0, exit);
        AssertEq("No duplicate candidates found.", stdout.Trim());
    }
    finally { TryDeleteDir(dir); }
});

Console.WriteLine($"\nResult: {passed} passed, {failed} failed, {passed + failed} total");
if (failed > 0) Environment.Exit(1);

// --- helpers -----------------------------------------------------------

void Run(string name, Action action)
{
    try { action(); passed++; Console.WriteLine($"PASS  {name}"); }
    catch (Exception ex) { failed++; Console.WriteLine($"FAIL  {name}\n      {ex.Message}"); }
}

static string PrepDir()
{
    var dir = Path.Combine(Path.GetTempPath(), $"dry4cs-test-{Guid.NewGuid()}");
    Directory.CreateDirectory(dir);
    return dir;
}

static void WriteCs(string dir, string name, string content)
{
    File.WriteAllText(Path.Combine(dir, name), content);
}

static (int ExitCode, string Stdout) RunScript(params string[] args)
{
    var (exit, stdout, _) = RunScriptFull(null, null, args);
    return (exit, stdout);
}

static (int ExitCode, string Stdout, string Stderr) RunScriptFull(string? cwd, Dictionary<string, string>? env, params string[] args)
{
    var psi = new ProcessStartInfo
    {
        FileName = "dotnet",
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false
    };
    if (cwd != null) psi.WorkingDirectory = cwd;
    foreach (var (k, v) in env ?? []) psi.Environment[k] = v;
    psi.ArgumentList.Add("run");
    psi.ArgumentList.Add(Path.GetFullPath("scripts/dry4cs.cs"));
    psi.ArgumentList.Add("--");
    foreach (var a in args) psi.ArgumentList.Add(a);
    using var proc = new Process { StartInfo = psi };
    proc.Start();
    var stderrTask = proc.StandardError.ReadToEndAsync();
    var stdout = proc.StandardOutput.ReadToEnd();
    proc.WaitForExit(120000);
    return (proc.ExitCode, stdout, stderrTask.Result);
}

static void Git(string dir, params string[] args)
{
    var psi = new ProcessStartInfo
    {
        FileName = "git",
        WorkingDirectory = dir,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false
    };
    foreach (var a in new[] { "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false" }) psi.ArgumentList.Add(a);
    foreach (var a in args) psi.ArgumentList.Add(a);
    using var proc = Process.Start(psi)!;
    proc.StandardOutput.ReadToEnd();
    proc.StandardError.ReadToEnd();
    proc.WaitForExit();
    if (proc.ExitCode != 0) throw new Exception($"git {string.Join(' ', args)} failed");
}

static void TryDeleteDir(string dir) { try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { } }

static void AssertEq<T>(T expected, T actual, string? msg = null)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception(msg ?? $"expected {expected} but got {actual}");
}

static void AssertExit(int expected, int actual)
{
    if (expected != actual) throw new Exception($"expected exit code {expected} but got {actual}");
}

static void AssertContains(string needle, string haystack)
{
    if (!haystack.Contains(needle, StringComparison.Ordinal))
        throw new Exception($"expected to find '{needle}' in '{haystack}'");
}
