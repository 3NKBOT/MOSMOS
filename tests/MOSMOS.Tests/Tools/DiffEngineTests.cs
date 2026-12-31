using MOSMOS.Tools;

namespace MOSMOS.Tests.Tools;

public sealed class DiffEngineTests
{
    [Fact]
    public void Generate_FileCreation_UsesDevNullAndAddsEveryLine()
    {
        var diff = UnifiedDiff.Generate(null, "line one\nline two\n", "src/New.cs");

        Assert.Contains("--- /dev/null", diff, StringComparison.Ordinal);
        Assert.Contains("+++ b/src/New.cs", diff, StringComparison.Ordinal);
        Assert.Contains("@@ -0,0 +1,2 @@", diff, StringComparison.Ordinal);
        Assert.Contains("\n+line one\n+line two\n", diff, StringComparison.Ordinal);
        var (added, removed) = UnifiedDiff.CountChanges(diff);
        Assert.Equal(2, added);
        Assert.Equal(0, removed);
    }

    [Fact]
    public void Generate_FileDeletion_UsesDevNullAndRemovesEveryLine()
    {
        var diff = UnifiedDiff.Generate("alpha\nbeta\n", null, "Old.txt");

        Assert.Contains("--- a/Old.txt", diff, StringComparison.Ordinal);
        Assert.Contains("+++ /dev/null", diff, StringComparison.Ordinal);
        Assert.Contains("@@ -1,2 +0,0 @@", diff, StringComparison.Ordinal);
        Assert.Contains("\n-alpha\n-beta\n", diff, StringComparison.Ordinal);
        var (added, removed) = UnifiedDiff.CountChanges(diff);
        Assert.Equal(0, added);
        Assert.Equal(2, removed);
    }

    [Fact]
    public void Generate_Modification_ShowsContextRemovedAndAddedLines()
    {
        var oldText = "one\ntwo\nthree\nfour\nfive\nsix\nseven\neight\nnine\nten\n";
        var newText = "one\ntwo\nthree\nfour\nfive\nSIX\nseven\neight\nnine\nten\n";

        var diff = UnifiedDiff.Generate(oldText, newText, "src/File.cs", contextLines: 2);

        Assert.Contains("--- a/src/File.cs", diff, StringComparison.Ordinal);
        Assert.Contains("+++ b/src/File.cs", diff, StringComparison.Ordinal);
        Assert.Contains("\n-six\n+SIX\n", diff, StringComparison.Ordinal);
        Assert.Contains("\n four\n five\n", diff, StringComparison.Ordinal);
        Assert.Contains("\n seven\n eight\n", diff, StringComparison.Ordinal);
        Assert.DoesNotContain(" nine", diff, StringComparison.Ordinal);
        var (added, removed) = UnifiedDiff.CountChanges(diff);
        Assert.Equal(1, added);
        Assert.Equal(1, removed);
    }

    [Fact]
    public void Generate_SeparateChangeRegions_ProducesTwoHunks()
    {
        var oldLines = Enumerable.Range(1, 30).Select(index => $"line {index}").ToArray();
        var newLines = oldLines.ToArray();
        newLines[1] = "line 2 changed";
        newLines[27] = "line 28 changed";

        var diff = UnifiedDiff.Generate(string.Join('\n', oldLines), string.Join('\n', newLines), "file.txt", contextLines: 2);

        Assert.Equal(2, diff.Split("@@ -").Length - 1);
        Assert.Equal(2, UnifiedDiff.CountChanges(diff).Added);
        Assert.Equal(2, UnifiedDiff.CountChanges(diff).Removed);
    }

    [Fact]
    public void Generate_IdenticalOrBothNull_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, UnifiedDiff.Generate("same\n", "same\n", "a.txt"));
        Assert.Equal(string.Empty, UnifiedDiff.Generate(null, null, "a.txt"));
        Assert.Empty(UnifiedDiff.Parse(string.Empty));
    }

    [Fact]
    public void Generate_HugeChangedRegion_FallsBackToReplaceAllWithoutExhaustingMemory()
    {
        var oldLines = Enumerable.Range(0, 2200).Select(index => "old " + index);
        var newLines = Enumerable.Range(0, 2200).Select(index => "new " + index);

        var diff = UnifiedDiff.Generate(string.Join('\n', oldLines), string.Join('\n', newLines), "big.txt");

        var (added, removed) = UnifiedDiff.CountChanges(diff);
        Assert.Equal(2200, added);
        Assert.Equal(2200, removed);
        Assert.Contains("@@ -1,2200 +1,2200 @@", diff, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_ClassifiesHeaderHunkAddedRemovedAndContextLines()
    {
        var diff = UnifiedDiff.Generate("a\nb\n", "a\nc\n", "f.txt");

        var lines = UnifiedDiff.Parse(diff);

        Assert.Equal(UnifiedDiffLineKind.FileHeader, lines[0].Kind);
        Assert.Equal(UnifiedDiffLineKind.FileHeader, lines[1].Kind);
        Assert.Contains(lines, line => line.Kind == UnifiedDiffLineKind.HunkHeader);
        Assert.Contains(lines, line => line.Kind == UnifiedDiffLineKind.Context && line.Text == " a");
        Assert.Contains(lines, line => line.Kind == UnifiedDiffLineKind.Removed && line.Text == "-b");
        Assert.Contains(lines, line => line.Kind == UnifiedDiffLineKind.Added && line.Text == "+c");
    }

    [Fact]
    public void ParseNumbered_ResolvesOldAndNewLineNumbersAcrossHunks()
    {
        var oldLines = Enumerable.Range(1, 12).Select(index => $"line {index}").ToArray();
        var newLines = oldLines.ToArray();
        newLines[1] = "line 2 changed";
        newLines[8] = "line 9 changed";
        var diff = UnifiedDiff.Generate(string.Join('\n', oldLines), string.Join('\n', newLines), "f.txt", contextLines: 1);

        var lines = UnifiedDiff.ParseNumbered(diff).Where(line => line.Kind != UnifiedDiffLineKind.FileHeader).ToList();

        var removed = lines.First(line => line.Kind == UnifiedDiffLineKind.Removed && line.Text == "line 2");
        Assert.Equal(2, removed.OldLine);
        Assert.Null(removed.NewLine);

        var added = lines.First(line => line.Kind == UnifiedDiffLineKind.Added && line.Text == "line 2 changed");
        Assert.Null(added.OldLine);
        Assert.Equal(2, added.NewLine);

        var laterAdded = lines.First(line => line.Kind == UnifiedDiffLineKind.Added && line.Text == "line 9 changed");
        Assert.Equal(9, laterAdded.NewLine);

        var contextAfter = lines.Last(line => line.Kind == UnifiedDiffLineKind.Context);
        Assert.NotNull(contextAfter.OldLine);
        Assert.Equal(contextAfter.OldLine, contextAfter.NewLine);
    }
}
