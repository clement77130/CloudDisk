using System.Diagnostics;
using System.Security.Cryptography;
using CloudDisk.Core;
using static CloudDisk.Tests.Bench;

namespace CloudDisk.Tests;

public class PathTests
{
    [Theory]
    [InlineData(".."), InlineData("."), InlineData(""), InlineData("a\\b"), InlineData("a/b"), InlineData("C:"), InlineData("a.txt:flux")]
    [InlineData("a.txt::$DATA"), InlineData("nom."), InlineData("nom "), InlineData("CON"), InlineData("nul.txt"), InlineData("COM1"), InlineData("a\0b"), InlineData("*")]
    public void Dangerous_names_are_invalid(string name) => Assert.False(PathGuard.IsValidName(name));

    [Theory]
    [InlineData("a.txt"), InlineData("été 2026.docx"), InlineData(".gitignore"), InlineData("CONTRAT.pdf"), InlineData("a..b")]
    public void Ordinary_names_are_valid(string name) => Assert.True(PathGuard.IsValidName(name));

    [Fact]
    public void Private_and_system_folders_cannot_be_shared()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var path in new[] { @"C:\", @"C:\Windows", @"C:\Windows\System32", @"C:\Users", profile, Path.Combine(profile, "AppData", "Local", "x"), @"C:\Users\QuelquUnDAutre\Documents" })
            Assert.NotNull(WindowsFolders.WhyNotShareable(path));
        Assert.Null(WindowsFolders.WhyNotShareable(Path.Combine(profile, "Documents")));
    }

    [Fact]
    public void Windows_folders_are_detected() => Assert.Contains(WindowsFolders.Detect(), f => f.Name == "Documents");
}

public class FileTests
{
    [Theory]
    [InlineData("/Documents/../Hidden/secret.txt", Err.BadPath)]
    [InlineData("/Documents/..\\Hidden\\secret.txt", Err.BadPath)]
    [InlineData("/Documents/a.txt:flux", Err.BadPath)]
    [InlineData("/C:/Windows/win.ini", Err.BadPath)]
    [InlineData("/Secret/secret.txt", Err.NotFound)]
    [InlineData("/Inconnu/x", Err.NotFound)]
    [InlineData("/", Err.Denied)]
    public async Task Files_outside_allowed_folders_cannot_be_read(string path, string error)
    {
        using var b = new Bench();
        await using var pc = await b.PairAsync();
        foreach (var op in new[] { "read", "hash" }) await Fails(error, () => pc.RequestAsync(new Msg { Op = op, Path = path, Count = 10 }));
    }

    [Fact]
    public async Task Links_cannot_lead_outside()
    {
        using var b = new Bench(Rights.Full);
        Process.Start(new ProcessStartInfo("cmd", $"/c mklink /J \"{b.Docs.Path}\\lien\" \"{b.Hidden.Path}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!.WaitForExit();
        Assert.True(File.Exists(Path.Combine(b.Docs.Path, "lien", "secret.txt")));
        await using var pc = await b.PairAsync();
        await Fails(Err.BadPath, () => pc.ListAsync("/Documents/lien", 0));
        await Fails(Err.BadPath, () => pc.RequestAsync(new Msg { Op = "read", Path = "/Documents/lien/secret.txt", Count = 10 }));
        await Fails(Err.BadPath, () => pc.CreateFolderAsync("/Documents/lien", "x"));
        await Fails(Err.BadPath, () => pc.RenameAsync("/Documents/lien/secret.txt", "x"));
        await Fails(Err.BadPath, () => pc.DeleteAsync("/Documents/lien/secret.txt"));
        Assert.Empty((await pc.SearchAsync("/Documents", "secret")).Entries);
        Assert.True(File.Exists(Path.Combine(b.Hidden.Path, "secret.txt")));
    }

    [Theory]
    [InlineData(Rights.Read, false, false), InlineData(Rights.Read | Rights.Write, true, false), InlineData(Rights.Read | Rights.Delete, false, true), InlineData(Rights.Full, true, true)]
    public async Task Rights_are_enforced_by_the_host(Rights rights, bool canWrite, bool canDelete)
    {
        using var b = new Bench(rights);
        await using var pc = await b.PairAsync();
        async Task Expect(bool allowed, Func<Task> action) { if (allowed) await action(); else await Fails(Err.Denied, action); }

        await Expect(canWrite, () => pc.CreateFolderAsync("/Documents", "Nouveau"));
        Assert.Equal(canWrite, Directory.Exists(Path.Combine(b.Docs.Path, "Nouveau")));
        await Expect(canWrite, () => pc.RenameAsync("/Documents/a.txt", "b.txt"));
        var file = canWrite ? "b.txt" : "a.txt";
        Assert.True(File.Exists(Path.Combine(b.Docs.Path, file)));
        await Expect(canDelete, () => pc.DeleteAsync("/Documents/" + file));
        Assert.Equal(!canDelete, File.Exists(Path.Combine(b.Docs.Path, file)));
        await Fails(Err.Denied, () => pc.DeleteAsync("/Documents"));
    }

    [Fact]
    public async Task Changing_rights_applies_immediately()
    {
        using var b = new Bench(Rights.Full);
        await using var pc = await b.PairAsync();
        await pc.CreateFolderAsync("/Documents", "un");
        b.Config.Update(d => d.Devices[0].Rights["docs"] = Rights.Read);
        await Fails(Err.Denied, () => pc.CreateFolderAsync("/Documents", "deux"));
        b.Config.Update(d => d.Devices[0].Rights["docs"] = Rights.None);
        await Fails(Err.NotFound, () => pc.ListAsync("/Documents", 0));
    }

    [Fact]
    public async Task Rename_never_overwrites_or_moves()
    {
        using var b = new Bench(Rights.Full);
        File.WriteAllText(Path.Combine(b.Docs.Path, "b.txt"), "autre");
        await using var pc = await b.PairAsync();
        await Fails(Err.Exists, () => pc.RenameAsync("/Documents/a.txt", "b.txt"));
        await Fails(Err.BadPath, () => pc.RenameAsync("/Documents/a.txt", "..\\a.txt"));
        await Fails(Err.Exists, () => pc.CreateFolderAsync("/Documents", "b.txt"));
        await pc.RenameAsync("/Documents/a.txt", "A.txt");
        Assert.Equal("autre", File.ReadAllText(Path.Combine(b.Docs.Path, "b.txt")));
    }

    [Fact]
    public async Task Large_folders_are_paged_without_loss()
    {
        using var b = new Bench();
        for (var i = 0; i < 1200; i++) File.WriteAllText(Path.Combine(b.Docs.Path, $"f{i}"), "");
        await using var pc = await b.PairAsync();
        var names = new HashSet<string>();
        long offset = 0;
        for (var more = true; more;)
        {
            (var entries, var received, more, _) = await pc.ListAsync("/Documents", offset);
            Assert.True(received <= Wire.PageSize);
            offset += received;
            foreach (var e in entries) Assert.True(names.Add(e.Name));
        }
        Assert.Equal(1201, names.Count);
    }

    [Theory]
    [InlineData(0), InlineData(1), InlineData(Wire.BlockSize), InlineData(Wire.BlockSize + 1), InlineData(50_000_000)]
    public async Task Download_is_identical(int size)
    {
        using var b = new Bench();
        var data = RandomNumberGenerator.GetBytes(size);
        var source = Path.Combine(b.Docs.Path, "gros fichier.bin");
        File.WriteAllBytes(source, data);
        await using var pc = await b.PairAsync();
        var target = Path.Combine(b.Root, "reçus");
        (long Received, long Size) last = default;
        var first = await Downloader.FileAsync(pc, "/Documents/gros fichier.bin", target, (r, s) => last = (r, s), default);
        Assert.Equal(data, File.ReadAllBytes(first));
        Assert.Equal((size, size), last);
        Assert.Equal(File.GetLastWriteTimeUtc(source), File.GetLastWriteTimeUtc(first));
        Assert.Contains("ZoneId=3", File.ReadAllText(first + ":Zone.Identifier"));
        var second = await Downloader.FileAsync(pc, "/Documents/gros fichier.bin", target, (_, _) => { }, default);
        Assert.Equal("gros fichier (2).bin", Path.GetFileName(second));
        Assert.Equal(2, Directory.GetFiles(target).Length);
    }

    [Fact]
    public async Task Interrupted_downloads_leave_nothing_behind()
    {
        using var b = new Bench();
        File.WriteAllBytes(Path.Combine(b.Docs.Path, "f.bin"), new byte[5_000_000]);
        var target = Path.Combine(b.Root, "reçus");
        await using var pc = await b.PairAsync();

        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Downloader.FileAsync(pc, "/Documents/f.bin", target, (_, _) => cancel.Cancel(), cancel.Token));
        Assert.Empty(Directory.GetFiles(target));
        Assert.True(pc.IsConnected);

        // Fichier modifié pendant la copie, puis coupure du réseau.
        await Fails(Err.Changed, () => Downloader.FileAsync(pc, "/Documents/f.bin", target,
            (r, _) => { if (r == Wire.BlockSize) File.AppendAllText(Path.Combine(b.Docs.Path, "f.bin"), "x"); }, default));
        await Fails(Err.Offline, () => Downloader.FileAsync(pc, "/Documents/f.bin", target, (_, _) => b.Host.Stop(), default));
        Assert.Empty(Directory.GetFiles(target));
    }

    [Fact]
    public async Task Search_and_folder_listing_cover_subfolders()
    {
        using var b = new Bench();
        Directory.CreateDirectory(Path.Combine(b.Docs.Path, "Vacances", "Été"));
        File.WriteAllText(Path.Combine(b.Docs.Path, "Vacances", "Été", "Plage.jpg"), "x");
        await using var pc = await b.PairAsync();
        Assert.Equal("/Documents/Vacances/Été/Plage.jpg", Assert.Single((await pc.SearchAsync("/Documents", "plage")).Entries).Path);
        var files = new List<(string, string)>();
        await foreach (var f in Downloader.FilesInAsync(pc, "/Documents/Vacances", default)) files.Add(f);
        Assert.Equal(("/Documents/Vacances/Été/Plage.jpg", @"Vacances\Été"), Assert.Single(files));
    }
}
