import { connect } from "node:net";
import { randomUUID } from "node:crypto";
import { createInterface } from "node:readline";

// The control version this client speaks. It must equal Control.Version in CopilotSatelite.Core/Control.cs, not the
// machine-to-machine Protocol.Version. A bridge on a different version refuses the frame rather than guessing at its
// meaning, so a mismatch is reported instead of half-working.
export const Version = 8;

export function NewId()
{
	return randomUUID().replaceAll("-", "");
}

// A failure the bridge reported for a specific request. It is distinguished from a transport error because the
// connection is still usable: the session can tell its user which request was refused and why.
export class BridgeRefusal extends Error
{
	constructor(reason)
	{
		super(reason);
		this.name = "BridgeRefusal";
	}
}

// The session's end of the local control connection. The bridge learns which session this is from the one-time
// bootstrap token presented on connect, so nothing sent afterwards needs to name the session, and nothing that
// did could be believed.
export class BridgeClient
{
	constructor(socket)
	{
		this.m_socket = socket;
		this.m_pending = new Map();
		this.m_on_delivery = null;
		this.m_on_connect = null;
		this.m_on_repositories = null;
		this.m_on_spawn = null;
		this.m_on_models = null;
		this.m_on_archive = null;
		this.m_on_inventory = null;
		this.m_on_binding_ended = null;
		this.m_on_closed = null;
		this.m_closed = false;

		// The token this session will present if the pipe drops. It is only ever held in memory: writing it
		// down would recreate the replayable credential that making bootstrap tokens single-use removed.
		this.m_renewal = null;

		// Frames are newline-delimited JSON, so the reader is what bounds a frame rather than however much this
		// client is willing to buffer.
		this.m_lines = createInterface({ input: socket, crlfDelay: Infinity });
		this.m_lines.on("line", line => this.Receive(line));
		socket.on("close", () => this.Closed(new Error("The bridge closed the connection.")));
		socket.on("error", error => this.Closed(error));
	}

	// Connects and says which session this is: the token from a previous connection if there is one, otherwise
	// the session's own identifiers. The pipe's ACL is what proves the connection comes from this account;
	// naming a session grants nothing until the user offers that session to a machine. The control version goes
	// with it, because a bridge on another version refuses the connection rather than serving it half-understood.
	static Connect(pipe_name, hello)
	{
		return new Promise((resolve, reject) =>
		{
			const socket = connect(`\\\\.\\pipe\\${pipe_name}`);
			socket.once("error", reject);
			socket.once("connect", () =>
			{
				socket.removeListener("error", reject);
				socket.write(`${JSON.stringify({ ...hello, version: Version })}\n`);
				resolve(new BridgeClient(socket));
			});
		});
	}

	OnDelivery(handler)
	{
		this.m_on_delivery = handler;
	}

	// Handles a tray-selected offer as a bridge-initiated request so the session remains the component that
	// performs and adopts its own bind.
	OnConnect(handler)
	{
		this.m_on_connect = handler;
	}

	// Lists the repositories configured in this machine's Copilot app, for a paired machine choosing where to start a session.
	OnRepositories(handler)
	{
		this.m_on_repositories = handler;
	}

	// Creates a new Copilot session on this machine and resolves with its host session identifier.
	OnSpawn(handler)
	{
		this.m_on_spawn = handler;
	}

	// Lists the models this machine's Copilot app can run, for a paired machine choosing one for a new session.
	OnModels(handler)
	{
		this.m_on_models = handler;
	}

	// Archives a session on this machine, given its host session identifier.
	OnArchive(handler)
	{
		this.m_on_archive = handler;
	}

	// Lists all sessions known to the app, independently of runtime connections.
	OnSessionInventory(handler)
	{
		// The app query is owned by the session that can run its native tools.
		this.m_on_inventory = handler;
	}

	// Receives a persisted revocation for one binding held by this session.
	OnBindingEnded(handler)
	{
		// The consumer matches the binding ID before restoring its local selections.
		this.m_on_binding_ended = handler;
	}

	// The token to present on the next connection, or null if the bridge never issued one. A session without
	// one cannot prove itself again and has to be re-registered by the human.
	get Renewal()
	{
		return this.m_renewal;
	}

	OnClosed(handler)
	{
		this.m_on_closed = handler;
	}

	// Sends a request and resolves with its result. Replies are matched by correlation identifier because an
	// unsolicited delivery can arrive between a request and its answer.
	Request(kind, payload)
	{
		const correlation_id = NewId();
		return new Promise((resolve, reject) =>
		{
			if (this.m_closed)
			{
				reject(new Error("The bridge connection is closed."));
				return;
			}

			this.m_pending.set(correlation_id, { resolve, reject });
			this.Write({ version: Version, kind, correlation_id, payload });
		});
	}

	// Reports what this session's runtime did with a delivery. The correlation identifier is the message, so the
	// outcome names that specific delivery and cannot be mistaken for another.
	Report(message_id, state, runtime_message_id = null, detail = null)
	{
		this.Write({
			version: Version, kind: "result", correlation_id: message_id,
			payload: { state, runtime_message_id: runtime_message_id ?? undefined, detail: detail ?? undefined },
		});
	}

	Write(frame)
	{
		this.m_socket.write(`${JSON.stringify(frame)}\n`);
	}

	Receive(line)
	{
		let frame;
		try
		{
			frame = JSON.parse(line);
		}
		catch
		{
			// A frame this client cannot parse is not evidence about any particular request, so no pending
			// request is failed by it.
			return;
		}

		switch (frame.kind)
		{
			case "welcome":
			{
				this.m_renewal = frame.payload.renewal_token;
				return;
			}
			case "delivery":
			{
				void this.m_on_delivery?.(frame.correlation_id, frame.payload.message);
				return;
			}
			case "connect":
			{
				void this.Answer(frame, this.m_on_connect, "connect to a shared session", async handler =>
				{
					await handler(frame.payload);
					return { id: frame.payload.share_id };
				});
				return;
			}
			case "repositories":
			{
				void this.Answer(frame, this.m_on_repositories, "list repositories", async handler => ({ projects: await handler() }));
				return;
			}
			case "spawn":
			{
				void this.Answer(frame, this.m_on_spawn, "start sessions", async handler => ({ host_session_id: await handler(frame.payload) }));
				return;
			}
			case "models":
			{
				void this.Answer(frame, this.m_on_models, "list models", async handler => ({ models: await handler() }));
				return;
			}
			case "archive":
			{
				void this.Answer(frame, this.m_on_archive, "archive sessions", async handler =>
				{
					await handler(frame.payload.host_session_id);
					return { id: frame.payload.host_session_id };
				});
				return;
			}
			case "session_inventory":
			{
				// A failed inventory query returns a failure, not an empty inventory.
				void this.Answer(frame, this.m_on_inventory, "list sessions", async handler => ({ session_ids: await handler() }));
				return;
			}
			case "binding_ended":
			{
				// An acknowledgement prevents a notice arriving before handler registration from being lost.
				void this.Answer(frame, this.m_on_binding_ended, "handle an ended binding", async handler =>
				{
					// The callback matches the binding before restoring local selections.
					await handler(frame.payload);
					return { id: frame.payload.binding_id };
				});
				return;
			}
			case "result":
			case "failure":
			{
				const pending = this.m_pending.get(frame.correlation_id);
				if (!pending)
					return;

				this.m_pending.delete(frame.correlation_id);
				if (frame.kind === "failure")
					pending.reject(new BridgeRefusal(frame.payload.reason));
				else
					pending.resolve(frame.payload);

				return;
			}
			default:
			{
				return;
			}
		}
	}

	// Answers a bridge-initiated request with the payload 'invoke' builds from 'handler', or with the reason it failed.
	// 'ability' completes the sentence "This session cannot ..." for a session with no handler registered.
	async Answer(frame, handler, ability, invoke)
	{
		try
		{
			// Run the handler first so a failure is reported in place of a result.
			if (!handler)
				throw new Error(`This session cannot ${ability}.`);

			const payload = await invoke(handler);
			this.Write({ version: Version, kind: "result", correlation_id: frame.correlation_id, payload });
		}
		catch (error)
		{
			this.Write({
				version: Version,
				kind: "failure",
				correlation_id: frame.correlation_id,
				payload: { reason: error instanceof Error ? error.message : String(error) },
			});
		}
	}

	// Every request still waiting is failed when the connection goes, because none of them can ever be answered
	// now and a caller left awaiting one would hang instead of reporting the outage.
	Closed(error)
	{
		if (this.m_closed)
			return;

		this.m_closed = true;
		for (const pending of this.m_pending.values())
			pending.reject(error);

		this.m_pending.clear();
		this.m_on_closed?.(error);
	}

	Dispose()
	{
		this.Closed(new Error("The session closed the bridge connection."));
		this.m_lines.close();
		this.m_socket.destroy();
	}
}
