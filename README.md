# dry4cs

dry4cs finds candidate duplicate C# code across files and directories. It reports fuzzy structural matches by filename and line range so another mechanism can evaluate and reduce duplication.

## Overview

dry4cs compares methods, constructors, operators, property, indexer and event accessors, expression-bodied properties and indexers, and local functions (nested ones too) by first parsing each into a Roslyn syntax tree and converting it into normalized syntax nodes. The normalized form is then walked to collect a set of structural fingerprints, one for the whole member and one for each nested sub-node.

Similarity is Jaccard similarity over those fingerprint sets:

```
score = shared fingerprints / all fingerprints seen in either member
```

A score of `1.0` means the normalized structures have the same fingerprint set. Lower scores mean the members still share structure, but each member also has some structure the other does not. The default `--threshold 0.82` reports candidates whose normalized structures are close enough to be worth review.

For example, these two methods score `1.0`: their names, parameter names, local variable names, and called method names differ, but those incidental identifiers normalize away and the retained structure is identical.

```csharp
int SimpleA(int a, int b)
{
    return a + b;
}

int SimpleB(int x, int y)
{
    return x + y;
}
```

These two methods score about `0.92`. Most of the normalized structure is shared, but `ReceiptSummary` has one extra query (the `taxable` filter), so the Jaccard intersection is smaller than the union.

```csharp
object InvoiceSummary(List<Invoice> orders)
{
    var paid = orders.Where(o => o.IsPaid).ToList();
    var domestic = paid.Where(o => o.Region == "US").ToList();
    var sorted = domestic.OrderBy(o => o.Date).ToList();
    var amounts = sorted.Select(o => o.Amount).ToList();
    var taxes = amounts.Select(a => a * 0.08m).ToList();
    var ids = sorted.Select(o => o.Id).ToList();
    var customers = sorted.Select(o => o.Customer).ToList();
    var regions = sorted.GroupBy(o => o.Region).ToList();
    var flagged = sorted.Where(o => o.IsFlagged).ToList();

    return new
    {
        Count = sorted.Count,
        FirstId = ids.FirstOrDefault(),
        LastId = ids.LastOrDefault(),
        Customers = customers.ToHashSet(),
        Regions = regions.Select(g => g.Key),
        Flagged = flagged.Count,
        Total = amounts.Sum(),
        Tax = taxes.Sum()
    };
}

object ReceiptSummary(List<Invoice> rows)
{
    var closed = rows.Where(r => r.IsPaid).ToList();
    var local = closed.Where(r => r.Region == "US").ToList();
    var ordered = local.OrderBy(r => r.Date).ToList();
    var amounts = ordered.Select(r => r.Amount).ToList();
    var taxable = ordered.Where(r => r.IsFlagged).ToList();
    var taxes = amounts.Select(a => a * 0.08m).ToList();
    var ids = ordered.Select(r => r.Id).ToList();
    var customers = ordered.Select(r => r.Customer).ToList();
    var regions = ordered.GroupBy(r => r.Region).ToList();
    var flagged = ordered.Where(r => r.IsFlagged).ToList();

    return new
    {
        Count = ordered.Count,
        FirstId = ids.FirstOrDefault(),
        LastId = ids.LastOrDefault(),
        Customers = customers.ToHashSet(),
        Regions = regions.Select(g => g.Key),
        Flagged = flagged.Count,
        Total = amounts.Sum(),
        Tax = taxes.Sum()
    };
}
```

## Normalization

dry4cs uses the Roslyn C# syntax tree to parse source code. Each method body is converted into a normalized tree where:

- All identifiers (method names, parameter names, local variables, member access) become `:id`
- All type keywords (`int`, `string`, `bool`, etc.) become `:type`
- All literal values (`42`, `"hello"`, `true`, `null`) become `:literal`
- All `typeof(T)` expressions become `:typeof`
- All `sizeof(T)` expressions become `:sizeof`
- All other leaf syntax nodes use their Roslyn `SyntaxKind` as a lowercase tag

The Roslyn `SyntaxKind` for each interior node is preserved as the structural tag. For example, an `if` statement becomes `(IfStatement ...)`, a `for` loop becomes `(ForStatement ...)`, and a binary addition becomes `(AddExpression ...)`. This preserves the shape of control flow, expressions, and nesting while stripping away incidental naming details.

## Usage

```
dotnet scripts/dry4cs.cs -- [options] [file-or-directory ...]
```

Without a path, the current directory is searched. A path that does not exist is an error (exit 1). Numbers are always read and printed with the invariant culture (`--threshold 0.9`, `score=0.91`), whatever the locale.

Options:

```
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
```

Normalized syntax nodes are the structural pieces dry4cs counts after parsing a C# member and replacing identifiers, types, and literal values with generic markers. Syntax kind, collection shape, control flow structure, and nesting depth are preserved, so two members with different names or constants can still match when their structure is similar. `--min-nodes` filters out normalized members smaller than the given node count before duplicate comparison.

Examples:

```
dotnet scripts/dry4cs.cs -- src
dotnet scripts/dry4cs.cs -- src/Service.cs src/Repository.cs
dotnet scripts/dry4cs.cs -- --json --threshold 0.9 src
dotnet scripts/dry4cs.cs -- src --exclude '**/Migrations/**' --exclude '**/obj/**'
dotnet scripts/dry4cs.cs -- src --affected-since origin/main
dotnet scripts/dry4cs.cs -- src --affected-since origin/main --fail-on-duplicates
```

Paths in the report (text and JSON) are relative to the current directory when the file is under it, and absolute otherwise.

### Excluding files

`--exclude GLOB` can be given several times. Globs are matched case-insensitively against the path relative to the directory argument (or to the current directory for a file named directly), for example `**/Migrations/**` or `**/*.Tests/**`. Excluded files are left out of the search set entirely, so they are neither parsed nor used as a comparison partner.

### Affected mode

`--affected-since REF` limits the report to what a change touches. The changed `.cs` files are the files that differ between `git merge-base REF HEAD` and the working tree (committed, staged, unstaged and untracked files). The whole search set is still parsed and compared, but only pairs with at least one side in a changed file are reported, so new code duplicating old code is found while untouched pairs stay quiet. When no `.cs` file changed, dry4cs prints a short note and exits 0. When git cannot work out the changed files (unknown ref, for example `origin/main` never fetched, no git repository, git not installed), dry4cs prints a warning on stderr, runs no check and exits 0, so a report-only hook never blocks a push; with `--fail-on-duplicates` it exits 1 instead.

### Exit codes

- `0`: the run completed, whether or not duplicates were found (report-only), or `--affected-since` could not be resolved (warning on stderr).
- `1`: a usage error (bad option value, a path that does not exist), or, with `--fail-on-duplicates`, at least one candidate was reported or `--affected-since` could not be resolved.

`--fail-on-duplicates` is new; without it the exit code behaves as it did before. Usage errors already exited 1 and still do.

Every file named on the command line participates in the same duplication search. When an argument is a directory, dry4cs recursively includes every `.cs` file under that directory in the same search set. For example, `dotnet scripts/dry4cs.cs -- src test/Service.cs` compares candidates from `test/Service.cs` against candidates from every C# source file under `src`, as well as comparing those files with each other.

Default text output is intended for quick reading:

```
DUPLICATE score=0.92
  src/billing/InvoiceService.cs:20-43
  src/billing/InvoiceService.cs:45-69
```

JSON output is intended for tools:

```json
{
	"candidates": [
		{
			"score": 0.9245283018867925,
			"left": {
				"file": "src/billing/InvoiceService.cs",
				"start_line": 20,
				"end_line": 43
			},
			"right": {
				"file": "src/billing/InvoiceService.cs",
				"start_line": 45,
				"end_line": 69
			},
			"left_nodes": 258,
			"right_nodes": 278
		}
	]
}
```

## Run

```
dotnet scripts/dry4cs.cs -- <path>
```

The script uses the `#:package` directive to reference `Microsoft.CodeAnalysis.CSharp` via NuGet. The first run will restore the package.

## How it works

1. **Parse** each `.cs` file with the Roslyn C# parser into a syntax tree.
2. **Extract** every form with code to compare: methods, constructors, destructors, operators, conversion operators, property/indexer/event accessors, expression-bodied properties and indexers, and local functions (nested and top-level ones included) that have bodies. A form is never reported against one nested inside it, such as a method and one of its local functions.
3. **Normalize** each member's syntax tree by replacing identifiers, types, and literals with generic markers while preserving the Roslyn `SyntaxKind` tags.
4. **Fingerprint** each normalized tree by collecting the string representation of every sub-node into a set.
5. **Compare** pairs of members using Jaccard similarity over their fingerprint sets. Since `J(A, B) <= min(|A|, |B|) / max(|A|, |B|)`, members are sorted by fingerprint count and a pair is skipped, without computing the intersection, when its size ratio is already below the threshold; this never drops a pair that would score at or above it.
6. **Report** pairs whose similarity meets or exceeds the threshold, sorted by score descending.

## Tests

```
dotnet tests/test-dry4cs.cs --
```

Tests create temporary directories with sample `.cs` files, run the dry4cs script as a subprocess, and assert on exit codes and output.
