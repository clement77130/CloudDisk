using System.Diagnostics;
using System.Security.Cryptography;
using CloudDisk.Core;
using CloudDisk.Drive;
using static CloudDisk.Tests.Bench;

namespace CloudDisk.Tests;

/// <summary>Montent un vrai lecteur Windows. WinFsp doit être installé.</summary>
public class DriveTests
{
    static async Task<(Bench, RemotePc, RemoteDrive)> MountAsync(Rights rights = Rights.Read, Action<Bench>? prepare = null)
    {
        Assert.True(RemoteDrive.IsAvailable, "WinFsp n'est pas installé.");
        var b = new Bench(rights);
        prepare?.Invoke(b);
        var pc = await b.PairAsync();
        return (b, pc, RemoteDrive.Mount(pc));
    }

    [Fact]
    public async Task Drive_shows_the_shared_folders_only()
    {
        var (b, pc, drive) = await MountAsync(prepare: b => Directory.CreateDirectory(Path.Combine(b.Docs.Path, "Été")));
        using (b) await using (pc) using (drive)
        {
            var info = new DriveInfo(drive.Letter);
            Assert.True(info.IsReady);
            Assert.StartsWith("CloudDisk - ", info.VolumeLabel);
            Assert.Equal(new DriveInfo(b.Docs.Path[..1]).TotalSize, info.TotalSize);
            Assert.Equal([drive.Letter + @"\Documents"], Directory.GetFileSystemEntries(drive.Letter + @"\"));
            Assert.Equal(["a.txt", "Été"], Directory.GetFileSystemEntries(drive.Letter + @"\Documents").Select(Path.GetFileName).Order());
            Assert.Equal("bonjour", File.ReadAllText(drive.Letter + @"\documents\A.TXT"));
            Assert.Equal(File.GetLastWriteTimeUtc(Path.Combine(b.Docs.Path, "a.txt")), File.GetLastWriteTimeUtc(drive.Letter + @"\Documents\a.txt"));
            Assert.False(Path.Exists(drive.Letter + @"\Secret"));
            Assert.False(Path.Exists(drive.Letter + @"\Documents\absent.txt"));
        }
    }

    [Fact]
    public async Task Large_file_is_copied_identically_by_windows()
    {
        var data = RandomNumberGenerator.GetBytes(60_000_001);
        var (b, pc, drive) = await MountAsync(prepare: b => File.WriteAllBytes(Path.Combine(b.Docs.Path, "gros.bin"), data));
        using (b) await using (pc) using (drive)
        {
            var copy = Path.Combine(b.Root, "copie.bin");
            using var cmd = Process.Start(new ProcessStartInfo("cmd", $"/c copy /b {drive.Letter}\\Documents\\gros.bin \"{copy}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!;
            await cmd.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40));
            Assert.Equal(SHA256.HashData(data), SHA256.HashData(File.ReadAllBytes(copy)));

            // Lectures dispersées et simultanées, comme un lecteur vidéo.
            using var file = File.OpenHandle(drive.Letter + @"\Documents\gros.bin");
            await Parallel.ForAsync(0, 200, async (_, ct) =>
            {
                var at = Random.Shared.Next(data.Length);
                var buffer = new byte[Random.Shared.Next(1, 200_000)];
                var n = await RandomAccess.ReadAsync(file, buffer, at, ct);
                Assert.True(data.AsSpan(at, n).SequenceEqual(buffer.AsSpan(0, n)));
                Assert.Equal(Math.Min(buffer.Length, data.Length - at), n);
            });
        }
    }

    [Fact]
    public async Task Large_folder_is_listed_completely()
    {
        var (b, pc, drive) = await MountAsync(prepare: b => { for (var i = 0; i < 1500; i++) File.WriteAllText(Path.Combine(b.Docs.Path, $"fichier numero {i}.txt"), ""); });
        using (b) await using (pc) using (drive)
            Assert.Equal(1501, Directory.GetFiles(drive.Letter + @"\Documents").Distinct().Count());
    }

    /// <summary>Le lecteur est en lecture seule, même si l'appareil a tous les droits.</summary>
    [Fact]
    public async Task Nothing_can_be_changed_or_run_from_the_drive()
    {
        var (b, pc, drive) = await MountAsync(Rights.Full, b => File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), Path.Combine(b.Docs.Path, "outil.exe")));
        using (b) await using (pc) using (drive)
        {
            var file = drive.Letter + @"\Documents\a.txt";
            Assert.ThrowsAny<UnauthorizedAccessException>(() => File.WriteAllText(file, "x"));
            Assert.ThrowsAny<UnauthorizedAccessException>(() => File.WriteAllText(drive.Letter + @"\Documents\nouveau.txt", "x"));
            Assert.ThrowsAny<UnauthorizedAccessException>(() => File.Delete(file));
            Assert.ThrowsAny<Exception>(() => File.Move(file, drive.Letter + @"\Documents\b.txt"));
            Assert.ThrowsAny<Exception>(() => Directory.CreateDirectory(drive.Letter + @"\Documents\x"));
            Assert.Equal(5, Assert.Throws<System.ComponentModel.Win32Exception>(() =>
                Process.Start(new ProcessStartInfo(drive.Letter + @"\Documents\outil.exe") { UseShellExecute = false, CreateNoWindow = true })).NativeErrorCode);
            Assert.Equal(["a.txt", "outil.exe"], Directory.GetFiles(b.Docs.Path).Select(Path.GetFileName).Order());
            Assert.Equal("bonjour", File.ReadAllText(Path.Combine(b.Docs.Path, "a.txt")));
        }
    }

    /// <summary>Le cache de Windows ne doit pas masquer ce qui change sur l'hôte.</summary>
    [Fact]
    public async Task Changes_on_the_host_become_visible()
    {
        var (b, pc, drive) = await MountAsync();
        using (b) await using (pc) using (drive)
        {
            var folder = drive.Letter + @"\Documents";
            Assert.Equal("bonjour", File.ReadAllText(folder + @"\a.txt"));
            Assert.Single(Directory.GetFiles(folder));
            File.WriteAllText(Path.Combine(b.Docs.Path, "a.txt"), "un texte plus long");
            File.WriteAllText(Path.Combine(b.Docs.Path, "b.txt"), "nouveau");
            await Until(() => Directory.GetFiles(folder).Length == 2);
            await Until(() => File.ReadAllText(folder + @"\a.txt") == "un texte plus long");
            File.WriteAllText(Path.Combine(b.Docs.Path, "a.txt"), "UN TEXTE PLUS LONG"); // Même taille.
            await Until(() => File.ReadAllText(folder + @"\a.txt") == "UN TEXTE PLUS LONG");
            File.Delete(Path.Combine(b.Docs.Path, "b.txt"));
            await Until(() => !File.Exists(folder + @"\b.txt") && Directory.GetFiles(folder).Length == 1);
        }
    }

    [Fact]
    public async Task Programs_run_from_the_drive_only_when_allowed()
    {
        using var b = new Bench(Rights.Full);
        File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), Path.Combine(b.Docs.Path, "outil.exe"));
        await using var pc = await b.PairAsync();
        using var drive = RemoteDrive.Mount(pc, allowPrograms: true);
        using var program = Process.Start(new ProcessStartInfo(drive.Letter + @"\Documents\outil.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        Assert.Contains(Environment.UserName, await program.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(20)), StringComparison.OrdinalIgnoreCase);
        await program.WaitForExitAsync();
        Assert.Equal(0, program.ExitCode);
        Assert.ThrowsAny<UnauthorizedAccessException>(() => File.WriteAllText(drive.Letter + @"\Documents\a.txt", "x"));
    }

    [Fact]
    public async Task Drive_disappears_when_the_connection_ends()
    {
        var (b, pc, drive) = await MountAsync();
        using (b) await using (pc)
        {
            using var open = File.OpenRead(drive.Letter + @"\Documents\a.txt");
            b.Host.Revoke(Identity.Fingerprint(b.ClientId));
            await Until(() => !DriveInfo.GetDrives().Any(d => d.Name.StartsWith(drive.Letter)));
        }
    }

    [Fact]
    public async Task Two_drives_use_two_letters()
    {
        var (b1, pc1, drive1) = await MountAsync();
        var (b2, pc2, drive2) = await MountAsync();
        using (b1) using (b2) await using (pc1) await using (pc2) using (drive1) using (drive2)
            Assert.NotEqual(drive1.Letter, drive2.Letter);
    }
}
