using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

public class MachineBookTests
{
	[Fact]
	public void a_newly_paired_machine_is_added()
	{
		var kept = MachineBook.With([Peer("desktop")], Peer("laptop"));

		Assert.Equal(["desktop", "laptop"], kept.Select(p => p.DisplayName));
	}

	// A machine that was reinstalled comes back with the same identifier and a new key. Keeping both entries
	// would leave the user looking at a machine that can never connect.
	[Fact]
	public void pairing_again_after_a_reinstall_replaces_the_old_entry()
	{
		var known = new[] { Peer("desktop"), Peer("laptop") };
		var reinstalled = known[1] with { Fingerprint = Hash("laptop-new-key") };

		var kept = MachineBook.With(known, reinstalled);

		Assert.Equal(["desktop", "laptop"], kept.Select(p => p.DisplayName));
		Assert.Equal(Hash("laptop-new-key"), kept.Single(p => p.DisplayName == "laptop").Fingerprint);
	}

	// The same key arriving under a new identifier is the same machine too, and the stale entry would be just
	// as dead as in the other direction.
	[Fact]
	public void pairing_again_under_a_new_identifier_replaces_the_old_entry()
	{
		var known = new[] { Peer("desktop"), Peer("laptop") };
		var renamed = known[1] with { DeviceId = Ids.New(), DisplayName = "laptop-renamed" };

		var kept = MachineBook.With(known, renamed);

		Assert.Equal(["desktop", "laptop-renamed"], kept.Select(p => p.DisplayName));
	}

	[Fact]
	public void removing_a_machine_leaves_the_others_alone()
	{
		var known = new[] { Peer("desktop"), Peer("laptop") };

		var kept = MachineBook.Without(known, known[0].Fingerprint);

		Assert.Equal(["laptop"], kept.Select(p => p.DisplayName));
	}

	[Fact]
	public void removing_a_machine_that_is_not_known_changes_nothing()
	{
		var known = new[] { Peer("desktop") };

		var kept = MachineBook.Without(known, Hash("stranger"));

		Assert.Equal(["desktop"], kept.Select(p => p.DisplayName));
	}

	private static PairedPeer Peer(string name)
	{
		return new PairedPeer(Ids.New(), Hash(name), name, new string('f', 64));
	}

	private static string Hash(string text)
	{
		return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
	}
}
