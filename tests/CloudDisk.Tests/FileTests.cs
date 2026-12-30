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
    [InlineData(0), InlineData(1), InlineData(Wire.MaxBody), InlineData(Wire.MaxBody + 1), InlineData(50_000_000)]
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
    public async Task Cancelled_or_mixed_downloads_leave_nothing_behind()
    {
        using var b = new Bench();
        File.WriteAllBytes(Path.Combine(b.Docs.Path, "f.bin"), new byte[60_000_000]);
        var target = Path.Combine(b.Root, "reçus");
        await using var pc = await b.PairAsync();

        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Downloader.FileAsync(pc, "/Documents/f.bin", target, (_, _) => cancel.Cancel(), cancel.Token));
        Assert.Empty(Directory.GetFiles(target));
        Assert.True(pc.IsConnected);

        // Fichier modifié pendant la copie.
        await Fails(Err.Changed, () => Downloader.FileAsync(pc, "/Documents/f.bin", target,
            (r, _) => { if (r == Wire.MaxBody) File.AppendAllText(Path.Combine(b.Docs.Path, "f.bin"), "x"); }, default));
        Assert.Empty(Directory.GetFiles(target));
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public async Task Interrupted_download_resumes_with_the_right_content(bool changedMeanwhile)
    {
        using var b = new Bench();
        var source = Path.Combine(b.Docs.Path, "f.bin");
        var data = RandomNumberGenerator.GetBytes(40_000_123);
        File.WriteAllBytes(source, data);
        var target = Path.Combine(b.Root, "reçus");
        await using (var pc = await b.PairAsync())
            await Fails(Err.Offline, () => Downloader.FileAsync(pc, "/Documents/f.bin", target, (r, _) => { if (r >= 20_000_000) pc.DisposeAsync().AsTask().Wait(); }, default));
        Assert.EndsWith(".clouddisk", Assert.Single(Directory.GetFiles(target))); // Jamais le vrai nom sur un fichier incomplet.

        if (changedMeanwhile)
        {
            data = RandomNumberGenerator.GetBytes(data.Length);
            File.WriteAllBytes(source, data);
        }
        b.Host.NewCode();
        await using var again = await b.PairAsync();
        long start = 0;
        var path = await Downloader.FileAsync(again, "/Documents/f.bin", target, (r, _) => { if (start == 0) start = r; }, default, rewind: 4 * Wire.MaxBody);
        Assert.Equal(data, File.ReadAllBytes(path));
        Assert.Equal(!changedMeanwhile, start > 10_000_000);
    }

    [Fact]
    public async Task Folder_copy_is_complete_and_only_fetches_what_is_missing()
    {
        using var b = new Bench();
        var game = Path.Combine(b.Docs.Path, "Jeu");
        Directory.CreateDirectory(Path.Combine(game, "data", "vide"));
        for (var i = 0; i < 60; i++) File.WriteAllText(Path.Combine(game, "data", $"{i}.txt"), "contenu " + i);
        var pack = RandomNumberGenerator.GetBytes(5_000_000);
        File.WriteAllBytes(Path.Combine(game, "pack.bin"), pack);
        File.WriteAllText(Path.Combine(game, "ouvert.txt"), "x");
        var target = Path.Combine(b.Root, "reçus");
        await using var pc = await b.PairAsync();
        (long Done, long Total) last = default;
        var size = Directory.GetFiles(game, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);

        using (File.Open(Path.Combine(game, "ouvert.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var (copied, failed) = await Downloader.FolderAsync(pc, "/Documents/Jeu", target, (_, _) => { }, default);
            Assert.Equal(61, copied);
            Assert.Equal(["/Documents/Jeu/ouvert.txt"], failed);
        }
        Assert.True(Directory.Exists(Path.Combine(target, "Jeu", "data", "vide")));
        Assert.Equal(pack, File.ReadAllBytes(Path.Combine(target, "Jeu", "pack.bin")));
        for (var i = 0; i < 60; i++) Assert.Equal("contenu " + i, File.ReadAllText(Path.Combine(target, "Jeu", "data", $"{i}.txt")));

        // Relancée, la copie complète ce qui manque, sans doublon « (2) ».
        var sent = b.Host.Sessions.Single().BytesSent;
        Assert.Equal((62, 0), await Downloader.FolderAsync(pc, "/Documents/Jeu", target, (d, t) => last = (d, t), default) is var r ? (r.Copied, r.Failed.Count) : default);
        Assert.Equal((size, size), last);
        Assert.Equal(1, b.Host.Sessions.Single().BytesSent - sent);
        Assert.Equal(62, Directory.GetFiles(target, "*", SearchOption.AllDirectories).Length);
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
        await foreach (var i in Downloader.ItemsInAsync(pc, "/Documents/Vacances", default)) if (!i.Entry.IsFolder) files.Add((i.RemotePath, i.RelativeFolder));
        Assert.Equal(("/Documents/Vacances/Été/Plage.jpg", @"Vacances\Été"), Assert.Single(files));
    }
}
