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
    var psi = new ProcessStartInfo
    {
        FileName = "dotnet",
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false
    };
    psi.ArgumentList.Add("run");
    psi.ArgumentList.Add("scripts/dry4cs.cs");
    psi.ArgumentList.Add("--");
    foreach (var a in args) psi.ArgumentList.Add(a);
    using var proc = new Process { StartInfo = psi };
    proc.Start();
    var stdout = proc.StandardOutput.ReadToEnd();
    proc.WaitForExit(30000);
    return (proc.ExitCode, stdout);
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
