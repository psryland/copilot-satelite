using System.Diagnostics;

namespace CopilotSatelite.Core;


// Why a binding stopped being usable. Kept distinct from transport state so a revoked binding is never
// reported as a network problem that might clear on its own.
public enum EBindingState
{
	Active,
	Revoked,
	Fenced,
}

// A share is the worker's explicit offer of one session to one peer. Local extension registration alone
// never publishes a session, so an unshared session is invisible even to an authenticated peer. The label is
// display-only and is never used to match, resume, or authorize work.
public sealed record Share(string ShareId, SessionRef Worker, string PeerDeviceId, string Label);

// The peer is retained independently of the share because the proxy side adopts a binding but does not own
// the share it came from. Forgetting that peer must still revoke the authority it introduced. WorkerLabel is the
// worker session's display name when the binding was made; it is display-only, like a share's label.
public sealed record BindingRecord(Binding Binding, string PeerDeviceId, string WorkerLabel, EBindingState State, string? Reason = null);

// Grants and bindings decide who may submit work into a session. The rule everywhere is that authority comes
// from the connection and the recorded grant, never from an identifier supplied in a message or tool argument.
public sealed class GrantBook
{
	private readonly Dictionary<string, Share> m_shares = [];
	private readonly Dictionary<string, BindingRecord> m_bindings = [];
	private readonly Store? m_store;
	private readonly Lock m_lock = new();

	public GrantBook(Store? store = null)
	{
		m_store = store;
		if (store is null)
			return;

		foreach (var share in store.LoadShares())
			m_shares[share.ShareId] = share;

		foreach (var binding in store.LoadBindings())
			m_bindings[binding.Binding.BindingId] = binding;
	}

	// The shares that exist now. Unlike bindings, a revoked share is removed rather than kept with a reason,
	// so this is exactly what a peer is currently allowed to bind to.
	public IReadOnlyCollection<Share> Shares
	{
		get
		{
			lock (m_lock)
			{
				return [.. m_shares.Values];
			}
		}
	}

	public Share CreateShare(SessionRef worker, string peer_device_id, string label)
	{
		if (!worker.IsValid)
			throw new ProtocolException("A share must name a valid worker session generation.");

		lock (m_lock)
		{
			if (m_shares.Values.Any(share => share.Worker == worker))
				throw new ProtocolException("This session is already shared. Stop sharing it before offering it again.");

			var share = new Share(Ids.New(), worker, peer_device_id, label);
			m_store?.SaveShare(share);
			m_shares[share.ShareId] = share;
			return share;
		}
	}

	// Replaces only a share's display label without changing the authority or bindings derived from it.
	public bool RenameShare(string share_id, string label)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(share_id);
		ArgumentException.ThrowIfNullOrWhiteSpace(label);

		// Persist a changed label under the same opaque share identity.
		lock (m_lock)
		{
			if (!m_shares.TryGetValue(share_id, out var share))
				throw new ProtocolException("Unknown or revoked share.");

			var renamed = share with { Label = label.Trim() };
			if (renamed == share)
				return false;

			m_store?.SaveShare(renamed);
			m_shares[share_id] = renamed;
			return true;
		}
	}

	// Revoking a share also fences its bindings, because continued execution authority would outlive the
	// permission it was derived from.
	public IReadOnlyList<Binding> Unshare(string share_id)
	{
		lock (m_lock)
		{
			if (!m_shares.Remove(share_id))
				return [];

			m_store?.RemoveShare(share_id);
			var affected = new List<Binding>();
			foreach (var (id, record) in m_bindings.ToArray())
			{
				if (record.Binding.ShareId == share_id && record.State == EBindingState.Active)
				{
					var revoked = record with { State = EBindingState.Revoked, Reason = "share_revoked" };
					m_store?.SaveBinding(revoked);
					m_bindings[id] = revoked;
					affected.Add(record.Binding);
				}
			}
			return affected;
		}
	}

	// The worker side owns the binding exclusively: a second proxy cannot attach to a session that is already
	// bound, which is what stops two orchestrators from driving one worker without either noticing.
	public Binding Bind(string share_id, SessionRef proxy)
	{
		lock (m_lock)
		{
			var share = m_shares.GetValueOrDefault(share_id)
				?? throw new ProtocolException("Unknown or revoked share.");
			return BindLocked(share, proxy);
		}
	}

	// A remote bind is accepted only from the authenticated machine the human offered the share to. The peer
	// identity comes from pinned TLS, never from a field supplied by the caller.
	public Binding Bind(string share_id, SessionRef proxy, string peer_device_id)
	{
		lock (m_lock)
		{
			if (!m_shares.TryGetValue(share_id, out var share))
				throw new ProtocolException("Unknown or revoked share.");

			if (share.PeerDeviceId != peer_device_id)
				throw new ProtocolException("This share was offered to a different machine.");

			return BindLocked(share, proxy);
		}
	}

	private Binding BindLocked(Share share, SessionRef proxy)
	{
		if (!proxy.IsValid)
			throw new ProtocolException("A binding must name a valid proxy session generation.");

		var existing = m_bindings.Values.FirstOrDefault(x => x.Binding.ShareId == share.ShareId && x.State == EBindingState.Active);
		if (existing is not null)
		{
			if (existing.Binding.Proxy == proxy)
				return existing.Binding;

			throw new ProtocolException("This session is already bound to another proxy.");
		}

		var binding = new Binding(Ids.New(), share.ShareId, proxy, share.Worker);
		var record = new BindingRecord(binding, share.PeerDeviceId, share.Label, EBindingState.Active);
		m_store?.SaveBinding(record);
		m_bindings[binding.BindingId] = record;
		return binding;
	}

	// Withdraws everything shared with one machine, for when the user stops trusting it. Bindings derived from
	// those shares are revoked with it, because execution authority that outlived the permission it came from
	// would let a forgotten machine keep working.
	public void RevokePeer(string peer_device_id, string reason)
	{
		lock (m_lock)
		{
			foreach (var share in m_shares.Values.Where(s => s.PeerDeviceId == peer_device_id).ToArray())
			{
				m_store?.RemoveShare(share.ShareId);
				m_shares.Remove(share.ShareId);
			}

			foreach (var (id, record) in m_bindings.ToArray())
			{
				if (record.PeerDeviceId == peer_device_id && record.State == EBindingState.Active)
				{
					var revoked = record with { State = EBindingState.Revoked, Reason = reason };
					m_store?.SaveBinding(revoked);
					m_bindings[id] = revoked;
				}
			}
		}
	}

	public BindingRecord? Find(string binding_id)
	{
		lock (m_lock)
		{
			return m_bindings.GetValueOrDefault(binding_id);
		}
	}

	public IReadOnlyCollection<BindingRecord> Bindings
	{
		get
		{
			lock (m_lock)
			{
				return m_bindings.Values.ToArray();
			}
		}
	}

	// The peer owns the share, so the binding it created has to be recorded here before its work can be
	// authorized. Adopting the same binding again is how a reconnect re-establishes it without forking the
	// conversation; adopting a conflicting definition of an existing binding is refused. The worker label is the
	// name the peer gave the controlled session, and it is not part of the binding's identity.
	public Binding Adopt(Binding binding, string peer_device_id, string worker_label)
	{
		if (!binding.Proxy.IsValid || !binding.Worker.IsValid)
			throw new ProtocolException("An adopted binding must name valid session generations.");

		if (string.IsNullOrWhiteSpace(peer_device_id))
			throw new ProtocolException("An adopted binding must name the authenticated peer that created it.");

		if (string.IsNullOrWhiteSpace(worker_label))
			throw new ProtocolException("An adopted binding must name the session it controls.");

		lock (m_lock)
		{
			if (m_bindings.TryGetValue(binding.BindingId, out var existing))
			{
				if (existing.Binding != binding || existing.PeerDeviceId != peer_device_id)
					throw new ProtocolException("This binding identity is already known with different participants.");

				return existing.Binding;
			}

			// The same exclusivity the worker side enforces: one proxy per worker session, or two orchestrators
			// could drive the same session without either seeing the other.
			var bound = m_bindings.Values.FirstOrDefault(x => x.State == EBindingState.Active && x.Binding.Worker == binding.Worker);
			if (bound is not null)
				throw new ProtocolException("That worker session is already bound to a proxy.");

			var record = new BindingRecord(binding, peer_device_id, worker_label.Trim(), EBindingState.Active);
			m_store?.SaveBinding(record);
			m_bindings[binding.BindingId] = record;
			return binding;
		}
	}

	// A reload replaces one side's instance while keeping its session. The old generation loses authority
	// immediately; it is never silently carried over to the new one.
	public void FenceGeneration(SessionRef replaced)
	{
		lock (m_lock)
		{
			foreach (var (id, record) in m_bindings.ToArray())
			{
				if (record.State != EBindingState.Active)
					continue;

				var affected = record.Binding.Proxy == replaced || record.Binding.Worker == replaced;
				if (affected)
				{
					var fenced = record with { State = EBindingState.Fenced, Reason = "generation_replaced" };
					m_store?.SaveBinding(fenced);
					m_bindings[id] = fenced;
				}
			}
		}
	}

	public void Revoke(string binding_id, string reason)
	{
		lock (m_lock)
		{
			if (m_bindings.TryGetValue(binding_id, out var record) && record.State == EBindingState.Active)
			{
				var revoked = record with { State = EBindingState.Revoked, Reason = reason };
				m_store?.SaveBinding(revoked);
				m_bindings[binding_id] = revoked;
			}
		}
	}

	// A peer may revoke only authority that same authenticated peer introduced. Unknown bindings are already
	// harmless and make revocation idempotent across a response lost during reconnect.
	public void RevokeFromPeer(string binding_id, string peer_device_id, string reason)
	{
		lock (m_lock)
		{
			if (!m_bindings.TryGetValue(binding_id, out var record))
				return;

			if (record.PeerDeviceId != peer_device_id)
				throw new ProtocolException("A machine cannot revoke a binding introduced by another peer.");

			if (record.State != EBindingState.Active)
				return;

			var revoked = record with { State = EBindingState.Revoked, Reason = reason };
			m_store?.SaveBinding(revoked);
			m_bindings[binding_id] = revoked;
		}
	}

	// Authorization is checked per envelope rather than once per connection, so a binding revoked mid-conversation
	// stops the very next message instead of the next reconnect.
	public void Authorize(Envelope message)
	{
		var record = Find(message.BindingId) ?? throw new ProtocolException("Unknown binding.");
		switch (record.State)
		{
			case EBindingState.Revoked:
			{
				throw new ProtocolException($"Binding revoked ({record.Reason}); it cannot carry further work.");
			}
			case EBindingState.Fenced:
			{
				throw new ProtocolException($"Binding fenced ({record.Reason}); the session generation it authorized has been replaced.");
			}
			case EBindingState.Active:
			{
				break;
			}
			default:
			{
				throw new ArgumentOutOfRangeException(nameof(message), record.State, "Unhandled binding state.");
			}
		}

		var endpoints = (message.Source, message.Target);
		var forward = endpoints == (record.Binding.Proxy, record.Binding.Worker);
		var reverse = endpoints == (record.Binding.Worker, record.Binding.Proxy);
		if (!forward && !reverse)
			throw new ProtocolException("Envelope endpoints do not match its binding.");

		// Only the worker can raise a human request, and only the proxy can answer one. Allowing either
		// direction would let a proxy manufacture approvals for work it does not own. Revocation is exempt
		// because either side must be able to withdraw its own participation.
		if (message.Kind == EEnvelopeKind.Revocation)
			return;

		var expected_forward = message.Kind switch
		{
			EEnvelopeKind.Task => true,
			EEnvelopeKind.Decision => true,
			EEnvelopeKind.Reply => false,
			EEnvelopeKind.Status => false,
			EEnvelopeKind.Request => false,
			EEnvelopeKind.Resolution => false,
			EEnvelopeKind.Revocation => throw new UnreachableException("Revocation is handled above."),
			_ => throw new ArgumentOutOfRangeException(nameof(message), message.Kind, "Unhandled envelope kind."),
		};
		if (forward != expected_forward)
			throw new ProtocolException($"A {message.Kind} envelope may not travel in that direction.");
	}
}
