using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

// Forgetting a machine has to withdraw what was shared with it, or a machine the user believes they removed
// would keep working through the authority it was already holding.
public class PeerRevocationTests
{
	private readonly GrantBook m_grants = new();

	// The point of forgetting a machine: work it had already been authorized for stops too.
	[Fact]
	public void forgetting_a_machine_stops_work_it_was_already_authorized_for()
	{
		var share = m_grants.CreateShare(Make.Session(), "laptop", "Laptop session");
		var binding = m_grants.Bind(share.ShareId, Make.Session());

		m_grants.RevokePeer("laptop", "machine_forgotten");

		Assert.Equal(EBindingState.Revoked, m_grants.Find(binding.BindingId)!.State);
	}

	[Fact]
	public void forgetting_a_machine_leaves_nothing_for_it_to_bind_to_afterwards()
	{
		var share = m_grants.CreateShare(Make.Session(), "laptop", "Laptop session");

		m_grants.RevokePeer("laptop", "machine_forgotten");

		Assert.Throws<ProtocolException>(() => m_grants.Bind(share.ShareId, Make.Session()));
	}

	// Machines are forgotten one at a time, so the others must be left exactly as they were.
	[Fact]
	public void forgetting_one_machine_leaves_the_others_working()
	{
		var kept = m_grants.CreateShare(Make.Session(), "shed", "Shed session");
		var kept_binding = m_grants.Bind(kept.ShareId, Make.Session());
		m_grants.CreateShare(Make.Session(), "laptop", "Laptop session");

		m_grants.RevokePeer("laptop", "machine_forgotten");

		Assert.Equal(EBindingState.Active, m_grants.Find(kept_binding.BindingId)!.State);
	}

	// The reason is what tells the user why work stopped, so it must survive to the refusal.
	[Fact]
	public void the_reason_a_machine_was_forgotten_is_reported_with_the_refusal()
	{
		var share = m_grants.CreateShare(Make.Session(), "laptop", "Laptop session");
		var binding = m_grants.Bind(share.ShareId, Make.Session());

		m_grants.RevokePeer("laptop", "machine_forgotten");

		var refusal = Assert.Throws<ProtocolException>(() => m_grants.Authorize(
			Make.Envelope(source: binding.Proxy, target: binding.Worker, binding_id: binding.BindingId)));

		Assert.Contains("machine_forgotten", refusal.Message);
	}

	[Fact]
	public void forgetting_a_machine_that_was_never_shared_with_changes_nothing()
	{
		var share = m_grants.CreateShare(Make.Session(), "shed", "Shed session");
		var binding = m_grants.Bind(share.ShareId, Make.Session());

		m_grants.RevokePeer("laptop", "machine_forgotten");

		Assert.Equal(EBindingState.Active, m_grants.Find(binding.BindingId)!.State);
	}

	// A proxy bridge has no copy of the worker's share, so revocation has to follow the authenticated peer
	// recorded when the returned binding was adopted.
	[Fact]
	public void forgetting_a_machine_revokes_a_binding_adopted_from_it()
	{
		var binding = new Binding(Ids.New(), Ids.New(), Make.Session(), Make.Session());
		m_grants.Adopt(binding, "laptop", "Session");

		m_grants.RevokePeer("laptop", "machine_forgotten");

		var record = m_grants.Find(binding.BindingId)!;
		Assert.Equal(EBindingState.Revoked, record.State);
		Assert.Equal("machine_forgotten", record.Reason);
	}

	[Fact]
	public void one_peer_cannot_revoke_a_binding_introduced_by_another()
	{
		var binding = new Binding(Ids.New(), Ids.New(), Make.Session(), Make.Session());
		m_grants.Adopt(binding, "laptop", "Session");

		Assert.Throws<ProtocolException>(() => m_grants.RevokeFromPeer(binding.BindingId, "shed", "revoked"));
		Assert.Equal(EBindingState.Active, m_grants.Find(binding.BindingId)!.State);
	}
}
