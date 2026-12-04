using SmartMove.Core;
using Xunit;

/// <summary>Match "veloce" dei duplicati: stessa dimensione + stessa data di creazione (tolleranza)
/// OPPURE stessa data di modifica al minuto. Più i bug corretti nel motore.</summary>
public class ModifiedMatchTests
{
    static readonly DateTime T = new(2024, 5, 1, 10, 0, 0);
    static FileEntry F(string path, DateTime created, DateTime modified, long size = 100) =>
        new(path, Path.GetFileName(path), Path.GetExtension(path).TrimStart('.'), size, created, modified);
    static DupGroup G(params FileEntry[] f) => new() { Size = f[0].Size, Files = f.ToList() };

    [Fact]
    public void SafeDeletes_SameModifiedMinute_DifferentCreation_IsSafe()
    {
        // creazione a 30 giorni di distanza, modifica nello stesso minuto (10:00) -> doppione sicuro
        var g = G(F("/1/a.jpg", T, T), F("/2/a.jpg", T.AddDays(30), T.AddSeconds(30)));
        var d = DuplicateSelector.SafeDeletes(g);
        Assert.Single(d);
    }

    [Fact]
    public void SafeDeletes_DifferentCreationAndModifiedMinute_NotSafe()
    {
        var g = G(F("/1/a.jpg", T, T), F("/2/a.jpg", T.AddDays(1), T.AddDays(1)));
        Assert.Empty(DuplicateSelector.SafeDeletes(g));
    }

    [Fact]
    public void SafeDeletes_MinuteBoundary_NotSafe()
    {
        // modifica 10:00:59 vs 10:01:01: solo 2 s di differenza ma minuti diversi -> non sicuro
        var g = G(F("/1/a.jpg", T, T.AddSeconds(59)), F("/2/a.jpg", T.AddDays(1), T.AddSeconds(61)));
        Assert.Empty(DuplicateSelector.SafeDeletes(g));
    }

    [Fact]
    public void SafeClusters_MergesCreationAndModifiedClusters()
    {
        // A-B stessa creazione (1 s), B-C stessa modifica (11:00), A-C niente in comune:
        // i cluster si fondono in un unico blocco sicuro {A,B,C} con una sola copia tenuta.
        var g = G(F("/1/a", T, T), F("/2/a", T.AddSeconds(1), T.AddHours(1)), F("/3/a", T.AddDays(40), T.AddHours(1)));
        var clusters = DuplicateSelector.SafeClusters(g);
        Assert.Single(clusters);
        Assert.Equal(3, clusters[0].Files.Count);
        Assert.Equal(2, DuplicateSelector.SafeDeletes(g).Count);
    }

    [Fact]
    public void SafeDeletes_ThreeSameModifiedMinute_KeepsOne()
    {
        var g = G(F("/1/a", T, T.AddMinutes(7)), F("/2/a", T.AddDays(2), T.AddMinutes(7)), F("/3/a", T.AddDays(9), T.AddMinutes(7)));
        Assert.Equal(2, DuplicateSelector.SafeDeletes(g).Count);
    }

    [Fact]
    public void SafeDeletes_CreationTolerance_StillWorks()
    {
        // comportamento storico: stessa creazione entro 2 s, modifica diversa -> comunque sicuro
        var g = G(F("/1/a", T, T), F("/2/a", T.AddSeconds(1), T.AddHours(3)));
        Assert.Single(DuplicateSelector.SafeDeletes(g));
    }
}

public class ModifiedFinderTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "smm_" + Guid.NewGuid().ToString("N"));
    public ModifiedFinderTests() => Directory.CreateDirectory(root);
    public void Dispose() { try { Directory.Delete(root, true); } catch { } }
    static readonly DateTime T = new(2024, 5, 1, 10, 0, 0);
    string W(string rel, int size, DateTime created, DateTime modified)
    {
        var p = Path.Combine(root, rel); File.WriteAllBytes(p, new byte[size]);
        File.SetCreationTime(p, created); File.SetLastWriteTime(p, modified); return p;
    }

    [Fact]
    public void FlagsDifferentModifiedMinutes()
    {
        W("a.jpg", 100, T, T); W("b.jpg", 100, T, T.AddDays(3));
        var g = DuplicateFinder.Find(root).Single();
        Assert.False(g.CreatedDiffer);
        Assert.True(g.ModifiedDiffer);
    }

    [Fact]
    public void SameModifiedMinute_NotFlagged()
    {
        W("a.jpg", 100, T, T); W("b.jpg", 100, T.AddDays(3), T.AddSeconds(20));
        var g = DuplicateFinder.Find(root).Single();
        Assert.True(g.CreatedDiffer);
        Assert.False(g.ModifiedDiffer);
    }

    [Fact]
    public void ModifiedMatch_MakesSafeEvenWithDifferentCreation()
    {
        W("a.jpg", 100, T, T); W("b.jpg", 100, T.AddDays(30), T.AddSeconds(10));
        var g = DuplicateFinder.Find(root).Single();
        Assert.True(g.CreatedDiffer);
        Assert.Single(DuplicateSelector.SafeDeletes(g));
    }

    [Fact]
    public void Without_RecomputesModifiedDiffer()
    {
        var g = new DupGroup
        {
            Size = 100,
            Files = new List<FileEntry>
            {
                new("/1/a", "a", "", 100, T, T),
                new("/2/a", "a", "", 100, T, T.AddMinutes(5)),
                new("/3/a", "a", "", 100, T, T),
            }
        };
        var left = DuplicateSelector.Without(new[] { g }, new HashSet<string> { "/2/a" }).Single();
        Assert.False(left.ModifiedDiffer);
    }
}

public class FolderSelfTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "smf_" + Guid.NewGuid().ToString("N"));
    public FolderSelfTests() => Directory.CreateDirectory(root);
    public void Dispose() { try { Directory.Delete(root, true); } catch { } }
    sealed class AutoSkip : IConflictPrompt { public ConflictChoice Ask(FileInfo s, FileInfo d) => new(ConflictAction.Skip, true); }

    [Fact]
    public void Copy_FolderIntoSameFolder_MakesCopia()
    {
        var d = Directory.CreateDirectory(Path.Combine(root, "foto")).FullName;
        File.WriteAllText(Path.Combine(d, "a.txt"), "x");
        var r = new SmartMover(new(), new AutoSkip()).Run(new[] { d }, root, op: Operation.Copy);
        Assert.Null(r.Fatal);
        Assert.True(File.Exists(Path.Combine(root, "foto - Copia", "a.txt")));
        Assert.True(File.Exists(Path.Combine(d, "a.txt")));   // origine intatta
    }

    [Fact]
    public void Move_FolderIntoSameFolder_NoOp()
    {
        var d = Directory.CreateDirectory(Path.Combine(root, "foto")).FullName;
        File.WriteAllText(Path.Combine(d, "a.txt"), "x");
        var r = new SmartMover(new(), new AutoSkip()).Run(new[] { d }, root, op: Operation.Move);
        Assert.Null(r.Fatal);
        Assert.True(File.Exists(Path.Combine(d, "a.txt")));
    }

    [Fact]
    public void Copy_FolderIntoItself_StillRefused()
    {
        var d = Directory.CreateDirectory(Path.Combine(root, "foto")).FullName;
        var inner = Directory.CreateDirectory(Path.Combine(d, "sub")).FullName;
        var r = new SmartMover(new(), new AutoSkip()).Run(new[] { d }, inner, op: Operation.Copy);
        Assert.NotNull(r.Fatal);
    }
}

public class OptionsDefaultsTests
{
    [Fact]
    public void DefaultOptions_InterceptCopy_True() => Assert.True(new SmartMoveOptions().InterceptCopy);
}
