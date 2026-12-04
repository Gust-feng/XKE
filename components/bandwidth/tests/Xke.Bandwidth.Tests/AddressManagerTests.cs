using Xke.Bandwidth;
using Xunit;

namespace Xke.Bandwidth.Tests;

public sealed class AddressManagerTests
{
    [Fact] public void ExistingAddressesRequireNoAdminAndAreNeverRecorded() {
        using var f = new Fixture(); f.Platform.Admin = false;
        var result = f.Manager.Apply("test", ["192.0.2.1"]);
        Assert.True(result.Ok); Assert.Empty(f.Manager.Managed); Assert.Equal(0, f.Platform.Writes);
    }
    [Fact] public void MissingAddressesDoNotAutomaticallyElevate() {
        using var f = new Fixture(); f.Platform.Admin = false;
        var result = f.Manager.Apply("test", ["192.0.2.2"]);
        Assert.True(result.NeedAdmin); Assert.False(result.Ok); Assert.Equal(0, f.Platform.Writes);
    }
    [Fact] public void ExistingDhcpAddressesAreReusedWithoutAdminOrMutation() {
        using var f = new Fixture(); f.Platform.Dhcp = true; f.Platform.Admin = false;
        Assert.True(f.Manager.Apply("test", ["192.0.2.1"]).Ok);
        Assert.Equal(0, f.Platform.Writes); Assert.Empty(f.Manager.Managed);
    }
    [Fact] public void DhcpAdaptersAddSkipAsSourceWithoutChangingDhcpOrPrimaryAddress() {
        using var f = new Fixture(); f.Platform.Dhcp = true;
        var applied = f.Manager.Apply("test", ["192.0.2.2"]);
        Assert.True(applied.Ok);
        Assert.True(f.Platform.Inspect("test").Dhcp);
        Assert.Contains(f.Platform.Entries, e => e.Ip == "192.0.2.2" && e.SkipAsSource);
        Assert.True(f.Manager.Clean("test").Ok);
        Assert.Equal("192.0.2.1", Assert.Single(f.Platform.Entries).Ip);
    }
    [Fact] public void ExplicitSameSubnetAdditionUsesSkipAsSourceAndCleanupPreservesOriginal() {
        using var f = new Fixture(); Assert.True(f.Manager.Apply("test", ["192.0.2.2"]).Ok);
        Assert.Equal("added", Assert.Single(f.Manager.Managed).Phase);
        Assert.True(f.Manager.Clean("test").Ok); Assert.Equal("192.0.2.1", Assert.Single(f.Platform.Entries).Ip);
    }
    [Fact] public void ReapplyingNewPoolReplacesSupersededManagedIpsWithoutAccumulating() {
        using var f = new Fixture();
        Assert.True(f.Manager.Apply("test", ["192.0.2.1", "192.0.2.2"]).Ok);
        var next = f.Manager.Apply("test", ["192.0.2.1", "192.0.2.3"]);
        Assert.True(next.Ok);
        Assert.Equal(["192.0.2.2"], next.Removed);
        Assert.Equal(["192.0.2.1", "192.0.2.3"], f.Platform.Entries.Select(e => e.Ip).ToArray());
        Assert.Equal("192.0.2.3", Assert.Single(f.Manager.Managed).Ip);
    }
    [Fact] public void OtherSubnetAndNetworkAddressAreNotGuessed() {
        using var f = new Fixture(); f.Platform.Admin = false;
        Assert.Throws<InvalidOperationException>(() => f.Manager.Apply("test", ["198.51.100.2"]));
        Assert.Throws<ArgumentException>(() => f.Manager.Apply("test", ["192.0.2.0"])); Assert.Equal(0, f.Platform.Writes);
    }
    [Fact] public void ChangedAddressIsNotForceDeleted() {
        using var f = new Fixture(); f.Manager.Apply("test", ["192.0.2.2"]);
        f.Platform.Entries[1] = f.Platform.Entries[1] with { SkipAsSource = false };
        Assert.False(f.Manager.Clean("test").Ok); Assert.Equal(2, f.Platform.Entries.Count); Assert.Single(f.Manager.Managed);
    }
    [Fact] public void PartialFailureRetainsAmbiguousRecoveryRecord() {
        using var f = new Fixture(); f.Platform.Fail = true;
        var result = f.Manager.Apply("test", ["192.0.2.2"]); Assert.False(result.Ok);
        Assert.Equal("pending", Assert.Single(f.Manager.Managed).Phase);
        f.Platform.Fail = false; Assert.True(f.Manager.Clean("test").Ok); // Address never appeared; journal can be discarded.
    }
    [Fact] public void PendingEntryWithSkipAsSourceIsCleanedUpAndApplyRecovers() {
        using var f = new Fixture(); f.Platform.FailAfterInsert = true;
        var failed = f.Manager.Apply("test", ["192.0.2.2"]);
        Assert.False(failed.Ok);
        Assert.Equal("pending", Assert.Single(f.Manager.Managed).Phase);
        Assert.Contains(f.Platform.Entries, e => e.Ip == "192.0.2.2" && e.SkipAsSource);

        // Re-applying while pending must not falsely succeed even if the tentative IP is visible.
        Assert.Throws<InvalidOperationException>(() => f.Manager.Apply("test", ["192.0.2.2"]));

        // Clean must remove the pending SkipAsSource address and clear the journal.
        var cleaned = f.Manager.Clean("test");
        Assert.True(cleaned.Ok);
        Assert.Equal(["192.0.2.2"], cleaned.Removed);
        Assert.Empty(f.Manager.Managed);
        Assert.Equal("192.0.2.1", Assert.Single(f.Platform.Entries).Ip);

        // Subsequent Apply recovers cleanly.
        f.Platform.FailAfterInsert = false;
        var recovered = f.Manager.Apply("test", ["192.0.2.2"]);
        Assert.True(recovered.Ok);
        Assert.Equal("added", Assert.Single(f.Manager.Managed).Phase);
    }
    [Fact] public void PendingEntryWithModifiedSkipAsSourceIsNotForceDeleted() {
        using var f = new Fixture(); f.Platform.FailAfterInsert = true;
        Assert.False(f.Manager.Apply("test", ["192.0.2.2"]).Ok);
        f.Platform.Entries[1] = f.Platform.Entries[1] with { SkipAsSource = false };
        Assert.False(f.Manager.Clean("test").Ok);
        Assert.Equal(2, f.Platform.Entries.Count);
        Assert.Single(f.Manager.Managed);
    }
    [Fact] public void DisconnectedAdapterRejectsApplyButAllowsClean() {
        using var f = new Fixture();
        Assert.True(f.Manager.Apply("test", ["192.0.2.2"]).Ok);
        f.Platform.Up = false;
        var writesBefore = f.Platform.Writes;
        Assert.Throws<InvalidOperationException>(() => f.Manager.Apply("test", ["192.0.2.3"]));
        Assert.Equal(writesBefore, f.Platform.Writes);

        var cleaned = f.Manager.Clean("test");
        Assert.True(cleaned.Ok);
        Assert.Equal(["192.0.2.2"], cleaned.Removed);
        Assert.Empty(f.Manager.Managed);
    }
    [Fact] public void SupersededPendingEntryIsCleanedUpOnReapply() {
        using var f = new Fixture(); f.Platform.FailAfterInsert = true;
        Assert.False(f.Manager.Apply("test", ["192.0.2.2"]).Ok);
        f.Platform.FailAfterInsert = false;
        var reapplied = f.Manager.Apply("test", ["192.0.2.3"]);
        Assert.True(reapplied.Ok);
        Assert.Equal(["192.0.2.2"], reapplied.Removed);
        Assert.Equal(["192.0.2.1", "192.0.2.3"], f.Platform.Entries.Select(e => e.Ip).ToArray());
        Assert.Equal("192.0.2.3", Assert.Single(f.Manager.Managed).Ip);
    }
    [Fact] public void CleanRemovesOrphanSkipAsSourceAddressesEvenWhenManagedListIsEmpty() {
        using var f = new Fixture();
        f.Platform.Entries.Add(new("192.0.2.2", 24, true));
        var result = f.Manager.Clean("test");
        Assert.True(result.Ok);
        Assert.Equal(["192.0.2.2"], result.Removed);
        Assert.Single(f.Platform.Entries);
    }
    private sealed class Fixture : IDisposable {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "xke-bw-address-" + Guid.NewGuid().ToString("N"));
        public Platform Platform { get; } = new(); public AddressManager Manager { get; }
        public Fixture() => Manager = new(new StateFiles(_root), Platform);
        public void Dispose() => Directory.Delete(_root, true);
    }
    private sealed class Platform : IAddressPlatform {
        public bool Admin = true, Dhcp, Fail, FailAfterInsert, Up = true; public int Writes;
        public List<AddressEntry> Entries = [new("192.0.2.1", 24, false)];
        public bool CanModify => Admin;
        public AddressSnapshot Inspect(string name) => new("test", "test", 3, Dhcp, Entries.ToArray(), Up);
        public void Add(int index, string ip, int prefix) {
            Writes++;
            if (Fail) throw new IOException("synthetic");
            Entries.Add(new(ip, prefix, true));
            if (FailAfterInsert) throw new IOException("synthetic dad timeout");
        }
        public void Remove(int index, string ip, int prefix) { Writes++; Entries.RemoveAll(a => a.Ip == ip); }
    }
}
