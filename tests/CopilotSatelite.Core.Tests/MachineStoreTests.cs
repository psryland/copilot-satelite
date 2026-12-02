using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

public class MachineStoreTests : IDisposable
{
	private readonly string m_folder = Path.Combine(Path.GetTempPath(), "satelite-" + Ids.New());

	public void Dispose()
	{
		if (Directory.Exists(m_folder))
			Directory.Delete(m_folder, true);

		GC.SuppressFinalize(this);
	}

	[Fact]
	public void a_machine_gets_an_identity_the_first_time_it_runs()
	{
		var identity = new MachineStore(m_folder).LoadOrCreate();

		Assert.True(Ids.IsId(identity.DeviceId));
		Assert.True(Ids.IsHash(identity.Fingerprint));
	}

	// The identity is what the other machine was shown and agreed to, so changing it would silently break every
	// pairing already made.
	[Fact]
	public void the_identity_is_the_same_one_after_a_restart()
	{
		var first = new MachineStore(m_folder).LoadOrCreate();
		var second = new MachineStore(m_folder).LoadOrCreate();

		Assert.Equal(first.DeviceId, second.DeviceId);
		Assert.Equal(first.Fingerprint, second.Fingerprint);
	}

	[Fact]
	public void the_identity_can_still_prove_itself_after_a_restart()
	{
		var first = new MachineStore(m_folder).LoadOrCreate();
		var second = new MachineStore(m_folder).LoadOrCreate();

		Assert.True(first.Certificate.HasPrivateKey);
		Assert.True(second.Certificate.HasPrivateKey);
	}

	[Fact]
	public void a_machine_is_named_after_the_computer_unless_told_otherwise()
	{
		Assert.Equal(Environment.MachineName, new MachineStore(m_folder).LoadOrCreate().DisplayName);
	}

	[Fact]
	public void a_chosen_name_is_kept()
	{
		new MachineStore(m_folder).LoadOrCreate("the shed");

		Assert.Equal("the shed", new MachineStore(m_folder).LoadOrCreate().DisplayName);
	}

	[Fact]
	public void paired_machines_are_still_there_after_a_restart()
	{
		var peers = new[] { Peer("laptop"), Peer("shed") };
		new MachineStore(m_folder).SavePeers(peers);

		var loaded = new MachineStore(m_folder).LoadPeers();

		Assert.Equal(peers.Select(p => p.DeviceId), loaded.Select(p => p.DeviceId));
		Assert.Equal(peers.Select(p => p.Fingerprint), loaded.Select(p => p.Fingerprint));
	}

	[Fact]
	public void forgetting_a_machine_lasts()
	{
		var store = new MachineStore(m_folder);
		var laptop = Peer("laptop");
		store.SavePeers([laptop, Peer("shed")]);

		store.SavePeers([laptop]);

		Assert.Equal("laptop", Assert.Single(new MachineStore(m_folder).LoadPeers()).DisplayName);
	}

	[Fact]
	public void a_machine_with_nothing_paired_yet_simply_has_none()
	{
		Assert.Empty(new MachineStore(m_folder).LoadPeers());
	}

	// Reporting no paired machines would look like a fresh install and invite pairing again, quietly discarding
	// machines the user already trusts.
	[Fact]
	public void a_damaged_list_of_machines_is_reported_rather_than_read_as_empty()
	{
		var store = new MachineStore(m_folder);
		store.SavePeers([Peer("laptop")]);
		File.WriteAllText(store.PeersPath, "{ not json");

		Assert.Throws<MachineStoreException>(() => store.LoadPeers());
	}

	// Minting a replacement would make every machine paired with this one refuse it without explaining why.
	[Fact]
	public void a_damaged_identity_is_reported_rather_than_quietly_replaced()
	{
		var store = new MachineStore(m_folder);
		store.LoadOrCreate();
		File.WriteAllText(store.IdentityPath, "{ not json");

		Assert.Throws<MachineStoreException>(() => store.LoadOrCreate());
	}

	// The key is the only thing stopping another machine claiming this identity, so the descriptive file must
	// carry nothing else. This checks the fields rather than searching the text, because JSON escaping can hide
	// a leaked key from a plain substring search.
	[Fact]
	public void the_readable_identity_holds_nothing_but_the_name_and_the_id()
	{
		var store = new MachineStore(m_folder);
		store.LoadOrCreate();

		using var document = JsonDocument.Parse(File.ReadAllText(store.IdentityPath));
		var fields = document.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();

		Assert.Equal(["device_id", "display_name"], fields);
	}

	private static PairedPeer Peer(string name)
	{
		return new PairedPeer(Ids.New(), Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name))), name, new string('f', 64));
	}
}
