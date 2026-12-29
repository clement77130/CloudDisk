using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using CloudDisk.Core;
using CloudDisk.Drive;
using static CloudDisk.Tests.Bench;

namespace CloudDisk.Tests;

/// <summary>Contrôles faits par l'hôte, sans passer par le lecteur : un client modifié ne doit rien pouvoir de plus.</summary>
public class HostWriteTests
{
    static readonly (Rights Needed, Func<string, Msg> Request)[] Operations =
    [
        (Rights.Write, p => new Msg { Op = "create", Path = p[..p.LastIndexOf('/')], Name = "neuf.txt" }),
        (Rights.Write, p => new Msg { Op = "write", Path = p, Body = [1] }),
        (Rights.Write, p => new Msg { Op = "resize", Path = p, Size = 1 }),
        (Rights.Write, p => new Msg { Op = "touch", Path = p, Stamp = DateTime.UtcNow.Ticks }),
        (Rights.Write, p => new Msg { Op = "flush", Path = p }),
        (Rights.Write, p => new Msg { Op = "move", Path = p, Target = "/Documents/deplace.txt", More = true }),
        (Rights.Write, p => new Msg { Op = "move", Path = "/Documents/autre.txt", Target = p, More = true }),
        (Rights.Delete, p => new Msg { Op = "candelete", Path = p }),
        (Rights.Delete, p => new Msg { Op = "rmdir", Path = p }),
    ];

    [Theory]
    [InlineData(Rights.Read), InlineData(Rights.Read | Rights.Write), InlineData(Rights.Read | Rights.Delete)]
    public async Task Every_change_needs_its_right(Rights rights)
    {
        using var b = new Bench(rights);
        File.WriteAllText(Path.Combine(b.Docs.Path, "autre.txt"), "autre");
        await using var pc = await b.PairAsync();
        foreach (var (needed, request) in Operations.Where(o => !rights.HasFlag(o.Needed)))
            await Fails(Err.Denied, () => pc.RequestAsync(request("/Documents/a.txt")));
        Assert.Equal("autre", File.ReadAllText(Path.Combine(b.Docs.Path, "autre.txt")));
        Assert.Equal("bonjour", File.ReadAllText(Path.Combine(b.Docs.Path, "a.txt")));
        Assert.Equal(2, Directory.GetFiles(b.Docs.Path).Length);
    }

    [Fact]
    public async Task Nothing_can_be_changed_outside_the_allowed_folders()
    {
        using var b = new Bench(Rights.Full);
        File.WriteAllText(Path.Combine(b.Docs.Path, "autre.txt"), "autre");
        Process.Start(new ProcessStartInfo("cmd", $"/c mklink /J \"{b.Docs.Path}\\lien\" \"{b.Hidden.Path}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!.WaitForExit();
        await using var pc = await b.PairAsync();
        foreach (var (path, error) in new[] { ("/Documents/lien/secret.txt", Err.BadPath), ("/Documents/../Hidden/secret.txt", Err.BadPath), ("/Documents/a.txt:flux", Err.BadPath), ("/Secret/secret.txt", Err.NotFound) })
            foreach (var (_, request) in Operations)
            {
                // Créer « neuf.txt » à côté de « a.txt:flux » est permis : le nom dangereux n'est pas utilisé.
                if (path.EndsWith(":flux") && request(path).Op == "create") continue;
                await Fails(error, () => pc.RequestAsync(request(path)));
            }
        // Ni le dossier partagé lui-même, ni la racine.
        await Fails(Err.Denied, () => pc.RequestAsync(new Msg { Op = "move", Path = "/Documents", Target = "/Documents/x" }));
        await Fails(Err.Denied, () => pc.RequestAsync(new Msg { Op = "rmdir", Path = "/Documents" }));
        await Fails(Err.Denied, () => pc.RequestAsync(new Msg { Op = "create", Path = "/", Name = "x" }));
        Assert.Equal("secret", File.ReadAllText(Path.Combine(b.Hidden.Path, "secret.txt")));
        Assert.Single(Directory.GetFiles(b.Hidden.Path));
    }

    [Fact]
    public async Task Existing_data_is_never_overwritten_by_accident()
    {
        using var b = new Bench(Rights.Full);
        File.WriteAllText(Path.Combine(b.Docs.Path, "autre.txt"), "autre");
        Directory.CreateDirectory(Path.Combine(b.Docs.Path, "plein"));
        File.WriteAllText(Path.Combine(b.Docs.Path, "plein", "cache.txt"), "x");
        File.SetAttributes(Path.Combine(b.Docs.Path, "plein", "cache.txt"), FileAttributes.Hidden);
        await using var pc = await b.PairAsync();
        await Fails(Err.Exists, () => pc.RequestAsync(new Msg { Op = "create", Path = "/Documents", Name = "a.txt" }));
        await Fails(Err.Exists, () => pc.RequestAsync(new Msg { Op = "move", Path = "/Documents/a.txt", Target = "/Documents/autre.txt" }));
        await Fails(Err.Exists, () => pc.RequestAsync(new Msg { Op = "move", Path = "/Documents/a.txt", Target = "/Documents/plein", More = true }));
        await Fails(Err.NotEmpty, () => pc.RequestAsync(new Msg { Op = "rmdir", Path = "/Documents/plein" }));
        await Fails(Err.NotFound, () => pc.RequestAsync(new Msg { Op = "write", Path = "/Documents/absent.txt", Body = [1] }));
        await Fails(Err.Protocol, () => pc.RequestAsync(new Msg { Op = "write", Path = "/Documents/a.txt", Offset = -1, Body = [1] }));
        await Fails(Err.Protocol, () => pc.RequestAsync(new Msg { Op = "resize", Path = "/Documents/a.txt", Size = -1 }));
        using (File.Open(Path.Combine(b.Docs.Path, "autre.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await Fails(Err.Busy, () => pc.RequestAsync(new Msg { Op = "candelete", Path = "/Documents/autre.txt" }));
        Assert.Equal("bonjour", File.ReadAllText(Path.Combine(b.Docs.Path, "a.txt")));
        Assert.Equal("autre", File.ReadAllText(Path.Combine(b.Docs.Path, "autre.txt")));
    }
}

/// <summary>Écriture à travers un vrai lecteur Windows.</summary>
public class DriveWriteTests
{
    static async Task With(Rights rights, Func<Bench, string, Task> test)
    {
        using var b = new Bench(rights);
        await using var pc = await b.PairAsync();
        using var drive = RemoteDrive.Mount(pc);
        await test(b, drive.Letter + @"\Documents");
    }

    static async Task<int> Cmd(string line)
    {
        using var cmd = Process.Start(new ProcessStartInfo("cmd", "/c " + line) { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        await cmd.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40));
        return cmd.ExitCode;
    }

    [Fact]
    public Task Files_are_created_changed_moved_and_deleted() => With(Rights.Full, (b, z) =>
    {
        string Real(string name) => Path.Combine(b.Docs.Path, name);
        File.WriteAllText(z + @"\sauvegarde.txt", "niveau 1");
        Assert.Equal("niveau 1", File.ReadAllText(Real("sauvegarde.txt")));
        File.AppendAllText(z + @"\sauvegarde.txt", " puis 2");
        Assert.Equal("niveau 1 puis 2", File.ReadAllText(Real("sauvegarde.txt")));
        File.WriteAllText(z + @"\sauvegarde.txt", "court"); // Plus court : aucun reste de l'ancien texte.
        Assert.Equal("court", File.ReadAllText(Real("sauvegarde.txt")));
        Assert.Equal("court", File.ReadAllText(z + @"\sauvegarde.txt"));
        Assert.Equal(5, new FileInfo(z + @"\sauvegarde.txt").Length);

        var date = new DateTime(2020, 5, 4, 3, 2, 1, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(z + @"\sauvegarde.txt", date);
        Assert.Equal(date, File.GetLastWriteTimeUtc(Real("sauvegarde.txt")));

        Directory.CreateDirectory(z + @"\jeu\niveaux");
        File.Move(z + @"\sauvegarde.txt", z + @"\jeu\niveaux\s.txt");
        Directory.Move(z + @"\jeu", z + @"\Mon jeu");
        Assert.Equal("court", File.ReadAllText(z + @"\Mon jeu\niveaux\s.txt"));
        Assert.Equal("court", File.ReadAllText(Real(@"Mon jeu\niveaux\s.txt")));
        File.Move(z + @"\a.txt", z + @"\A.TXT"); // Changement de casse seulement.
        Assert.Contains("A.TXT", Directory.GetFiles(b.Docs.Path).Select(Path.GetFileName));

        Assert.ThrowsAny<IOException>(() => Directory.Delete(z + @"\Mon jeu"));
        Assert.True(File.Exists(Real(@"Mon jeu\niveaux\s.txt")));
        Directory.Delete(z + @"\Mon jeu", recursive: true);
        Assert.False(Directory.Exists(Real("Mon jeu")));
        Assert.False(Directory.Exists(z + @"\Mon jeu"));
        return Task.CompletedTask;
    });

    /// <summary>Beaucoup de jeux et de logiciels écrivent un fichier temporaire, puis remplacent l'ancien.</summary>
    [Fact]
    public Task Safe_saves_replace_the_old_file() => With(Rights.Read | Rights.Write, (b, z) =>
    {
        File.WriteAllText(z + @"\s.tmp", "nouvelle");
        Assert.ThrowsAny<IOException>(() => File.Move(z + @"\s.tmp", z + @"\a.txt"));
        Assert.Equal("bonjour", File.ReadAllText(z + @"\a.txt"));
        File.Move(z + @"\s.tmp", z + @"\a.txt", overwrite: true);
        Assert.Equal("nouvelle", File.ReadAllText(z + @"\a.txt"));
        Assert.Equal("nouvelle", File.ReadAllText(Path.Combine(b.Docs.Path, "a.txt")));
        Assert.Single(Directory.GetFiles(b.Docs.Path));
        // Le droit d'écrire ne donne pas celui de supprimer.
        Assert.ThrowsAny<UnauthorizedAccessException>(() => File.Delete(z + @"\a.txt"));
        Assert.True(File.Exists(Path.Combine(b.Docs.Path, "a.txt")));
        return Task.CompletedTask;
    });

    [Fact]
    public Task Large_file_is_sent_identically_by_windows() => With(Rights.Full, async (b, z) =>
    {
        var data = RandomNumberGenerator.GetBytes(60_000_001);
        var source = Path.Combine(b.Root, "source.bin");
        File.WriteAllBytes(source, data);
        File.SetLastWriteTimeUtc(source, new DateTime(2021, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        Assert.Equal(0, await Cmd($"copy /b \"{source}\" {z}\\gros.bin"));
        var real = Path.Combine(b.Docs.Path, "gros.bin");
        Assert.Equal(SHA256.HashData(data), SHA256.HashData(File.ReadAllBytes(real)));
        Assert.Equal(File.GetLastWriteTimeUtc(source), File.GetLastWriteTimeUtc(real));
    });

    /// <summary>Écritures dispersées et lectures mêlées dans un même fichier, comparées à un fichier local.</summary>
    [Fact]
    public Task Random_writes_match_a_local_file() => With(Rights.Full, (b, z) =>
    {
        var random = new Random(7);
        var expected = new MemoryStream();
        using (var file = new FileStream(z + @"\base.dat", FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite, 1))
        using (var second = new FileStream(z + @"\base.dat", FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1))
            for (var i = 0; i < 300; i++)
            {
                var data = new byte[random.Next(1, 150_000)];
                random.NextBytes(data);
                expected.Position = file.Position = random.Next(0, (int)expected.Length + 70_000);
                expected.Write(data);
                file.Write(data);
                if (i % 40 == 39)
                {
                    expected.SetLength(expected.Length / 2);
                    file.SetLength(expected.Length);
                }
                var at = random.Next(0, (int)expected.Length);
                var read = new byte[Math.Min(5000, expected.Length - at)];
                second.Position = at; // Un autre programme voit aussitôt ce qui vient d'être écrit.
                second.ReadExactly(read);
                Assert.True(expected.GetBuffer().AsSpan(at, read.Length).SequenceEqual(read));
            }
        Assert.Equal(expected.ToArray(), File.ReadAllBytes(Path.Combine(b.Docs.Path, "base.dat")));
        return Task.CompletedTask;
    });

    /// <summary>Copier, renommer et déplacer un dossier avec le moteur de l'Explorateur, comme à la souris.</summary>
    [Fact]
    public Task Explorer_can_copy_rename_and_move() => With(Rights.Full, (b, z) =>
    {
        const int noWindows = 0x614;
        var source = Directory.CreateDirectory(Path.Combine(b.Root, "Mon jeu")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "data"));
        var data = RandomNumberGenerator.GetBytes(5_000_000);
        File.WriteAllBytes(Path.Combine(source, "data", "pack.bin"), data);
        File.WriteAllText(Path.Combine(source, "jeu.ini"), "son=1");
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
                dynamic folder = shell.NameSpace(z);
                folder.CopyHere(source, noWindows);
                folder.ParseName("Mon jeu").Name = "Jeu 2";
                Directory.CreateDirectory(z + @"\jeux");
                shell.NameSpace(z + @"\jeux").MoveHere(folder.ParseName("Jeu 2"), noWindows);
            }
            catch (Exception e) { error = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        Assert.Null(error);
        var real = Path.Combine(b.Docs.Path, "jeux", "Jeu 2");
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(real, "data", "pack.bin")));
        Assert.Equal("son=1", File.ReadAllText(Path.Combine(real, "jeu.ini")));
        Assert.Equal(["a.txt", "jeux"], Directory.GetFileSystemEntries(b.Docs.Path).Select(Path.GetFileName).Order());
        return Task.CompletedTask;
    });
    [Fact]
    public Task Many_files_are_extracted_and_removed() => With(Rights.Full, async (b, z) =>
    {
        var zip = Path.Combine(b.Root, "jeu.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            for (var i = 0; i < 40; i++)
            {
                using var writer = new StreamWriter(archive.CreateEntry($"dossier{i % 7}/fichier{i}.txt").Open());
                writer.Write(new string((char)('a' + i % 26), i * 50));
            }
        ZipFile.ExtractToDirectory(zip, z + @"\jeu");
        for (var i = 0; i < 40; i++)
            Assert.Equal(new string((char)('a' + i % 26), i * 50), File.ReadAllText(Path.Combine(b.Docs.Path, "jeu", $"dossier{i % 7}", $"fichier{i}.txt")));
        Assert.Equal(0, await Cmd($"rd /s /q {z}\\jeu"));
        Assert.False(Directory.Exists(Path.Combine(b.Docs.Path, "jeu")));
    });

    [Fact]
    public Task A_lost_connection_is_reported_to_the_program() => With(Rights.Full, async (b, z) =>
    {
        using var file = new FileStream(z + @"\partie.sav", FileMode.Create, FileAccess.Write, FileShare.Read, 1);
        file.Write(new byte[100_000]);
        var revoke = Task.Run(async () => { await Task.Delay(200); b.Host.Revoke(Identity.Fingerprint(b.ClientId)); });
        var written = 100_000L;
        Assert.ThrowsAny<Exception>(() =>
        {
            for (var i = 0; i < 100_000; i++)
            {
                file.Write(new byte[10_000]);
                written += 10_000;
            }
        });
        await revoke;
        // Tout ce que le programme croit enregistré est bien sur l'hôte.
        Assert.True(new FileInfo(Path.Combine(b.Docs.Path, "partie.sav")).Length >= written);
    });

    [Fact]
    public Task Rights_removed_during_use_apply_to_open_files() => With(Rights.Full, async (b, z) =>
    {
        using var file = new FileStream(z + @"\a.txt", FileMode.Open, FileAccess.Write, FileShare.Read, 1);
        b.Config.Update(d => d.Devices[0].Rights["docs"] = Rights.Read);
        Assert.ThrowsAny<Exception>(() => file.Write("piraté!"u8));
        Assert.Equal("bonjour", File.ReadAllText(Path.Combine(b.Docs.Path, "a.txt")));
        await Until(() => { try { File.WriteAllText(z + @"\b.txt", "x"); return false; } catch (UnauthorizedAccessException) { return true; } });
    });

    [Fact]
    public async Task Moving_between_two_shared_folders_works()
    {
        using var b = new Bench(Rights.Full);
        b.Owner = (_, _) => Task.FromResult<Dictionary<string, Rights>?>(new() { ["docs"] = Rights.Full, ["hidden"] = Rights.Full });
        await using var pc = await b.PairAsync();
        using var drive = RemoteDrive.Mount(pc);
        File.Move(drive.Letter + @"\Documents\a.txt", drive.Letter + @"\Secret\a.txt");
        Assert.Equal("bonjour", File.ReadAllText(Path.Combine(b.Hidden.Path, "a.txt")));
        Assert.False(File.Exists(Path.Combine(b.Docs.Path, "a.txt")));
        // Le premier niveau ne contient que les dossiers partagés.
        Assert.ThrowsAny<UnauthorizedAccessException>(() => File.WriteAllText(drive.Letter + @"\x.txt", "x"));
        Assert.ThrowsAny<Exception>(() => Directory.Move(drive.Letter + @"\Documents", drive.Letter + @"\Autre"));
        Assert.True(Directory.Exists(b.Docs.Path));
    }
}
