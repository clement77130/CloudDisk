using System.Net;
using System.Security.Cryptography;
using CloudDisk.Core;
using static CloudDisk.Tests.Bench;

namespace CloudDisk.Tests;

public sealed class CableTests : IDisposable
{
    readonly Bench _bench = new();

    [Fact]
    public void Only_a_faster_cable_is_chosen()
    {
        static Discovery.Link Link(string ip, bool wireless, long speed) => new(IPAddress.Parse(ip), IPAddress.Parse("255.255.255.0"), false, wireless, speed);
        Discovery.Link wifi = Link("192.168.1.5", true, 2_400), cable = Link("169.254.1.5", false, 1_000), fast = Link("169.254.2.5", false, 2_500);
        Assert.True(RemotePc.IsFaster(wifi, cable));
        Assert.True(RemotePc.IsFaster(cable, fast));
        Assert.False(RemotePc.IsFaster(fast, cable));
        Assert.False(RemotePc.IsFaster(cable, wifi));
        Assert.False(RemotePc.IsFaster(cable, cable));
    }

    [Fact]
    public async Task Changing_link_during_a_copy_keeps_it_going()
    {
        var data = RandomNumberGenerator.GetBytes(150_000_000);
        File.WriteAllBytes(Path.Combine(_bench.Docs.Path, "jeu.bin"), data);
        var notices = new List<string>();
        _bench.Host.Notice += text => { lock (notices) notices.Add(text); };
        await using var pc = await _bench.PairAsync();
        var closed = 0;
        pc.Closed += () => closed++;

        long done = 0;
        var copy = Downloader.FileAsync(pc, "/Documents/jeu.bin", Path.Combine(_bench.Root, "recu"), (d, _) => { Volatile.Write(ref done, d); Thread.Sleep(5); }, default);
        await Until(() => Volatile.Read(ref done) > 0);
        for (var i = 0; i < 3; i++) Assert.True(await pc.MoveToAsync(_bench.Address, _bench.ClientId, _ => true, default));
        Assert.False(await pc.MoveToAsync(_bench.Address, _bench.ClientId, _ => false, default));
        Assert.False(copy.IsCompleted);

        Assert.Equal(data, File.ReadAllBytes(await copy));
        await Until(() => _bench.Host.Sessions.Count == 1);
        Assert.Equal(0, closed);
        lock (notices) Assert.Single(notices);

        // La nouvelle liaison reste soumise à la révocation.
        _bench.Host.Revoke(Identity.Fingerprint(_bench.ClientId));
        await Until(() => closed == 1);
        await Fails(Err.Offline, () => pc.ListAsync("/", 0));
    }

    public void Dispose() => _bench.Dispose();
}