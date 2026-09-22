using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

public class GrantTests
{
	private readonly GrantBook m_grants = new();
	private readonly SessionRef m_worker = Make.Session();
	private readonly SessionRef m_proxy = Make.Session();

	private Binding Bind()
	{
		var share = m_grants.CreateShare(m_worker, "peer-device", "Laptop session");
		return m_grants.Bind(share.ShareId, m_proxy);
	}

	[Fact]
	public void A_session_that_was_never_shared_cannot_be_bound_even_by_an_authenticated_peer()
	{
		Assert.Throws<ProtocolException>(() => m_grants.Bind(Ids.New(), m_proxy));
	}

	[Fact]
	public void A_second_proxy_cannot_attach_to_a_session_that_is_already_bound()
	{
		var share = m_grants.CreateShare(m_worker, "peer-device", "Laptop session");
		m_grants.Bind(share.ShareId, m_proxy);

		Assert.Throws<ProtocolException>(() => m_grants.Bind(share.ShareId, Make.Session()));
	}

	[Fact]
	public void Rebinding_the_same_proxy_returns_the_existing_binding_so_a_reconnect_does_not_fork_the_conversation()
	{
		var share = m_grants.CreateShare(m_worker, "peer-device", "Laptop session");
		var first = m_grants.Bind(share.ShareId, m_proxy);
		var second = m_grants.Bind(share.ShareId, m_proxy);

		Assert.Equal(first.BindingId, second.BindingId);
	}

	[Fact]
	public void Revoking_the_share_stops_the_very_next_message_rather_than_waiting_for_a_reconnect()
	{
		var binding = Bind();
		var message = Make.Envelope(EEnvelopeKind.Task, m_proxy, m_worker, binding.BindingId);
		m_grants.Authorize(message);

		m_grants.Unshare(binding.ShareId);

		var error = Assert.Throws<ProtocolException>(() => m_grants.Authorize(message));
		Assert.Contains("revoked", error.Message, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void A_replaced_session_generation_loses_its_execution_authority()
	{
		var binding = Bind();
		m_grants.FenceGeneration(m_proxy);

		var message = Make.Envelope(EEnvelopeKind.Task, m_proxy, m_worker, binding.BindingId);
		var error = Assert.Throws<ProtocolException>(() => m_grants.Authorize(message));
		Assert.Contains("fenced", error.Message, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void A_fenced_binding_is_not_reported_as_a_transport_problem_that_might_clear_on_its_own()
	{
		var binding = Bind();
		m_grants.FenceGeneration(m_worker);

		var record = m_grants.Find(binding.BindingId);
		Assert.Equal(EBindingState.Fenced, record!.State);
		Assert.Equal("generation_replaced", record.Reason);
	}

	[Fact]
	public void An_envelope_whose_endpoints_do_not_match_its_binding_is_refused()
	{
		var binding = Bind();
		var message = Make.Envelope(EEnvelopeKind.Task, Make.Session(), m_worker, binding.BindingId);

		Assert.Throws<ProtocolException>(() => m_grants.Authorize(message));
	}

	[Fact]
	public void A_proxy_cannot_manufacture_a_human_request_for_work_it_does_not_own()
	{
		var binding = Bind();
		var message = Make.Envelope(EEnvelopeKind.Request, m_proxy, m_worker, binding.BindingId);

		Assert.Throws<ProtocolException>(() => m_grants.Authorize(message));
	}

	[Fact]
	public void The_worker_cannot_answer_its_own_human_request()
	{
		var binding = Bind();
		var message = Make.Envelope(EEnvelopeKind.Decision, m_worker, m_proxy, binding.BindingId);

		Assert.Throws<ProtocolException>(() => m_grants.Authorize(message));
	}

	[Fact]
	public void Either_side_may_withdraw_its_own_participation()
	{
		var binding = Bind();
		m_grants.Authorize(Make.Envelope(EEnvelopeKind.Revocation, m_proxy, m_worker, binding.BindingId));
		m_grants.Authorize(Make.Envelope(EEnvelopeKind.Revocation, m_worker, m_proxy, binding.BindingId));
	}

	[Fact]
	public void An_adopted_binding_lets_the_receiving_machine_authorize_work_the_peer_created()
	{
		var peer = new GrantBook();
		var binding = Bind();

		peer.Adopt(binding);

		peer.Authorize(Make.Envelope(EEnvelopeKind.Task, m_proxy, m_worker, binding.BindingId));
	}

	[Fact]
	public void Adopting_a_known_binding_again_is_how_a_reconnect_re_establishes_it()
	{
		var peer = new GrantBook();
		var binding = Bind();

		peer.Adopt(binding);
		peer.Adopt(binding);

		Assert.Single(peer.Bindings);
	}

	[Fact]
	public void A_binding_identity_cannot_be_redefined_to_name_different_participants()
	{
		var peer = new GrantBook();
		var binding = Bind();
		peer.Adopt(binding);

		var impostor = binding with { Proxy = Make.Session() };

		Assert.Throws<ProtocolException>(() => peer.Adopt(impostor));
	}

	[Fact]
	public void Adoption_cannot_be_used_to_attach_a_second_proxy_to_an_already_bound_session()
	{
		var peer = new GrantBook();
		peer.Adopt(Bind());

		var rival = new Binding(Ids.New(), Ids.New(), Make.Session(), m_worker);

		Assert.Throws<ProtocolException>(() => peer.Adopt(rival));
	}

	[Fact]
	public void A_binding_naming_a_malformed_session_is_refused_before_it_is_recorded()
	{
		var peer = new GrantBook();
		var binding = new Binding(Ids.New(), Ids.New(), new SessionRef("not-an-id", "also-not"), m_worker);

		Assert.Throws<ProtocolException>(() => peer.Adopt(binding));
		Assert.Empty(peer.Bindings);
	}

	[Fact]
	public void Normal_traffic_flows_in_both_directions_once_bound()
	{
		var binding = Bind();
		var task_id = Ids.New();

		m_grants.Authorize(Make.Envelope(EEnvelopeKind.Task, m_proxy, m_worker, binding.BindingId));
		m_grants.Authorize(Make.Envelope(EEnvelopeKind.Reply, m_worker, m_proxy, binding.BindingId, task_id));
		m_grants.Authorize(Make.Envelope(EEnvelopeKind.Status, m_worker, m_proxy, binding.BindingId, task_id));
	}
}
