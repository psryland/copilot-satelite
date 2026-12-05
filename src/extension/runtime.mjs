import { DecisionArguments, MirrorForm, RequestHash, ResolveRequest } from "./decisions.mjs";
import { NewId } from "./bridge-client.mjs";
import { ValidateRemoteRequest } from "./remote-provider.mjs";

// How much unsent work the extension will hold while the bridge is away. Past this the session is told rather
// than the outbox growing without limit, because unbounded growth turns a visible outage into a hidden one.
export const MaxOutbox = 256;
export const RemoteAdmissionTimeoutMs = 30000;

// Carries one Copilot session's traffic to and from the local bridge. Everything it learns about the session
// comes from SDK events, and everything it sends is a submission the bridge authorizes: this class has no
// authority of its own.
export class SessionRuntime
{
	constructor(session, bridge, role = null, admission_timeout = RemoteAdmissionTimeoutMs)
	{
		if (role !== null && !["proxy", "worker"].includes(role))
			throw new Error("A role is either proxy or worker.");

		this.m_session = session;
		this.m_bridge = bridge;
		this.m_admission_timeout = admission_timeout;

		// Unset until the session commits to one. A session cannot know at startup whether it will be offered
		// to a machine or will drive one, and every rule below refuses a message that does not match, so an
		// undecided session accepts nothing rather than guessing.
		this.m_role = role;
		this.m_binding_id = null;
		this.m_peer = null;
		this.m_tail = Promise.resolve();
		this.m_outbox = [];
		this.m_tasks = new Map();
		this.m_turns = new Map();
		this.m_tools = new Map();
		this.m_progress = new Map();
		this.m_requests = new Map();
		this.m_mirrors = new Map();
		this.m_remote_turns = new Map();
		this.m_provider_tasks = new Set();
		this.m_seen = new Set();
		this.m_turn = null;
		this.m_last_error = null;
	}

	get Bound()
	{
		return this.m_binding_id !== null;
	}

	get BindingId()
	{
		return this.m_binding_id;
	}

	// Serializing callbacks also handles assistant events emitted before send() returns its correlation ID: the
	// event that names a message can otherwise be processed before the map entry that identifies it exists.
	Schedule(action)
	{
		const next = this.m_tail.then(() => action());
		this.m_tail = next.catch(error => this.Report(error));
		return next;
	}

	// The same failure repeating every tick would bury the session log, so only a change is worth saying.
	async Report(error)
	{
		const message = error instanceof Error ? error.message : String(error);
		if (message === this.m_last_error)
			return;

		this.m_last_error = message;
		await this.m_session.log(`Satelite: ${message}`, { level: "error" });
	}

	get Role()
	{
		return this.m_role;
	}

	// Fixes what this session is, the first time it does something that decides it: being offered to a machine
	// makes it a worker, driving one makes it a proxy. It cannot be both, because the two roles disagree about
	// which messages the session is allowed to act on, so a second, different role is refused.
	AdoptRole(role)
	{
		if (!["proxy", "worker"].includes(role))
			throw new Error("A role is either proxy or worker.");

		if (this.m_role !== null && this.m_role !== role)
			throw new Error(`This session is already acting as the ${this.m_role}, and cannot also be the ${role}.`);

		this.m_role = role;
	}

	// Binds this session to its counterpart, fixing what it is at the same time: a session driving another is
	// the proxy, a session being driven is the worker.
	Attach(binding_id, peer, role)
	{
		if (role !== undefined)
			this.AdoptRole(role);

		if (this.Bound)
		{
			const same_peer =
				this.m_peer.session_id === peer.session_id &&
				this.m_peer.instance_id === peer.instance_id;
			if (this.m_binding_id !== binding_id || !same_peer)
				throw new Error("This session is already attached to a different shared session.");

			return;
		}

		this.m_binding_id = binding_id;
		this.m_peer = peer;
	}

	// Revocation ends the transport relationship but not the session's role or history. Keeping the proxy role
	// allows the same existing session to bind another offer without pretending its earlier conversation vanished.
	Detach()
	{
		// Nothing correlated to the old binding may be emitted through a replacement. This includes work held
		// during an outage and later session events whose runtime identifiers still belong to the old task.
		this.m_outbox = [];
		this.m_tasks.clear();
		this.m_turns.clear();
		this.m_tools.clear();
		this.m_progress.clear();
		this.m_requests.clear();
		this.m_turn = null;

		// A provider request cannot complete through a binding that no longer exists.
		for (const turn of this.m_remote_turns.values())
		{
			clearTimeout(turn.admission_timer);
			turn.reject(new Error("The remote session disconnected before completing the turn."));
		}

		this.m_remote_turns.clear();
		this.m_provider_tasks.clear();

		// A mirrored question cannot remain actionable after its authority is gone. Withdrawal is best effort
		// because the host may not have assigned the local form an identifier yet; the resolved flag still makes
		// any later human answer inert.
		for (const mirror of this.m_mirrors.values())
		{
			mirror.resolved = true;
			void this.Withdraw(mirror).catch(error => this.Report(error));
		}
		this.m_mirrors.clear();

		this.m_binding_id = null;
		this.m_peer = null;
	}

	// Submissions are held rather than dropped when the bridge is unreachable, so a reply produced during a
	// restart of the tray application is still delivered once it returns.
	async Send(kind, task, payload, extras = {})
	{
		if (!this.Bound)
			return;

		// Refusing new work when the outbox is full keeps the oldest, which is the part the other machine is
		// already waiting on. Silently growing would turn a visible outage into a hidden one.
		if (this.m_outbox.length >= MaxOutbox)
			throw new Error("Too much work is already waiting for the bridge; this one was not queued.");

		this.m_outbox.push({
			kind, binding_id: this.m_binding_id, target: this.m_peer, payload,
			task_id: task?.task_id ?? task?.message_id ?? undefined, ...extras,
		});
		await this.Flush();
	}

	// Sends one provider-backed prompt and resolves with the final reply from its correlated worker turn.
	async RequestRemote(remote_request, signal)
	{
		if (this.m_role !== "proxy" || !this.Bound)
			throw new Error("This session is not connected to a remote worker.");

		// Refuse before creating durable remote work when the bridge already knows there is no usable peer or
		// binding. A stale link is handled by the bridge's bounded acknowledgement wait during submission.
		const status = await this.m_bridge.Request("status", {});
		const binding = status.bindings?.find(candidate => candidate.binding_id === this.m_binding_id);
		if (binding?.state !== "active")
		{
			// Retire an ended binding so the caller can restore the local session's agent and model.
			this.Detach();
			throw new Error("This session no longer controls the other session; its binding is no longer active.");
		}

		if (binding.peer_connected !== true)
			throw new Error("The paired machine is not connected.");

		const task = ValidateRemoteRequest(remote_request);

		// Register correlation before submission because the worker can answer before the bridge acknowledges a
		// fast task back to this process.
		const task_id = NewId();
		return await new Promise((resolve, reject) =>
		{
			const aborted = () =>
			{
				const current = this.m_remote_turns.get(task_id);
				if (!current)
					return;

				this.m_remote_turns.delete(task_id);
				clearTimeout(current.admission_timer);
				reject(new Error("The local model request was cancelled before the remote turn completed."));
			};
			if (signal?.aborted)
			{
				aborted();
				return;
			}

			// Admission has its own bound; execution after admission may legitimately be a long profiling or UI task.
			const admission_timer = setTimeout(() =>
			{
				if (!this.m_remote_turns.delete(task_id))
					return;

				signal?.removeEventListener("abort", aborted);
				reject(new Error(`The remote session did not admit the task within ${this.m_admission_timeout / 1000} seconds.`));
			}, this.m_admission_timeout);
			const turn = { replies: [], resolve, reject, signal, aborted, admission_timer };
			this.m_remote_turns.set(task_id, turn);
			this.m_provider_tasks.add(task_id);
			if (this.m_provider_tasks.size > 256)
				this.m_provider_tasks.delete(this.m_provider_tasks.values().next().value);

			signal?.addEventListener("abort", aborted, { once: true });
			void this.m_bridge.Request("submit", {
				message_id: task_id,
				kind: "task",
				binding_id: this.m_binding_id,
				target: this.m_peer,
				payload: task,
			}).catch(error =>
			{
				if (!this.m_remote_turns.delete(task_id))
					return;

				clearTimeout(admission_timer);
				signal?.removeEventListener("abort", aborted);
				reject(error);
			});
		});
	}

	// Attaches the session to a replacement bridge connection and sends whatever it produced during the
	// outage. The outbox survives the connection precisely so a reply made meanwhile is not lost.
	async Rebind(bridge)
	{
		this.m_bridge = bridge;
		await this.Flush();
	}

	// The outbox is drained in order and an entry is removed only once the bridge has accepted it, so an outage
	// leaves the remaining work queued rather than half-sent.
	async Flush()
	{
		while (this.m_outbox.length)
		{
			await this.m_bridge.Request("submit", this.m_outbox[0]);
			this.m_outbox.shift();
		}
	}

	// A message the peer sent, already authorized and durably recorded by the bridge. The outcome reported here
	// is about this session's runtime alone: whether the work was admitted, refused, or cannot be told apart.
	async Deliver(message_id, message)
	{
		let reported = false;
		const report = (state, runtime_message_id = null, detail = null) =>
		{
			reported = true;
			this.m_bridge.Report(message_id, state, runtime_message_id, detail);
		};

		try
		{
			switch (message.kind)
			{
				case "task":
				case "reply":
				{
					const task = message.kind === "task" ? ValidateRemoteRequest(message.payload) : null;

					// A tray-created share does not pass through the extension's share tool, so the first
					// bridge-authorized task establishes the worker role and its counterpart.
					if (task && !this.Bound)
						this.Attach(message.binding_id, message.source, "worker");

					const expected_role = message.kind === "task" ? "worker" : "proxy";
					if (this.m_role !== expected_role || (message.kind === "reply" && typeof message.payload?.prompt !== "string"))
						throw new Error("Wrong role or invalid prompt payload.");

					// Provider replies remain model output after cancellation or completion, because injecting
					// a late delivery as a user message would send it back through the selected remote model.
					if (message.kind === "reply" && this.m_provider_tasks.has(message.task_id))
					{
						this.m_remote_turns.get(message.task_id)?.replies.push(message.payload.prompt);
						report("handled");
						return;
					}

					let runtime_id;
					try
					{
						// A remote task is the user's actual prompt. Only the explicit reply fallback needs a
						// transport label so it cannot be mistaken for something the local user typed.
						const prompt = task
							? task.prompt
							: `[Satelite reply]\n${message.payload.prompt}`;
						runtime_id = await this.m_session.send({
							prompt,
							...(task?.attachments.length ? {
								attachments: task.attachments.map(attachment => ({
									type: "blob",
									data: attachment.data,
									mimeType: attachment.mime_type,
									...(attachment.display_name ? { displayName: attachment.display_name } : {}),
								})),
							} : {}),
							source: "agent-copilot-satelite", mode: "enqueue",
						});
					}
					catch (error)
					{
						// The runtime may have accepted it before failing, so this is never recorded as a
						// failure: an automatic retry of work that did arrive would run it twice.
						report("admission_unknown", null, "The session runtime did not confirm the work; do not resubmit automatically.");
						throw error;
					}

					if (message.kind === "task")
						this.m_tasks.set(runtime_id, message);

					report("admitted", runtime_id);
					if (message.kind === "task")
						await this.Send("status", message, { state: "task_admitted" });

					return;
				}
				case "request":
				{
					await this.Mirror(message_id, message, report);
					return;
				}
				case "decision":
				{
					await this.Decide(message, report);
					return;
				}
				case "status":
				{
					const turn = this.m_remote_turns.get(message.task_id);
					if (message.payload.state === "task_admitted")
					{
						if (turn)
							clearTimeout(turn.admission_timer);

						report("handled");
						return;
					}

					// Session idle, not an individual model turn, completes the pending provider request.
					if (turn && message.payload.state === "task_completed")
					{
						this.m_remote_turns.delete(message.task_id);
						clearTimeout(turn.admission_timer);
						turn.signal?.removeEventListener("abort", turn.aborted);
						if (message.payload.aborted === true)
							turn.reject(new Error("The remote session was stopped before completing the task."));
						else
							turn.resolve(turn.replies.join("\n\n"));
					}

					await this.Resolved(message.payload);
					await this.m_session.log(`Satelite: the remote session ${this.Describe(message.payload)}.`);
					break;
				}
				default:
				{
					throw new Error(`Unsupported envelope kind: ${message.kind}`);
				}
			}

			report("handled");
		}
		catch (error)
		{
			// An outcome already reported is never overwritten. A send that failed after the runtime may have
			// accepted it is ambiguous, and recording that as a plain failure would invite an unsafe retry.
			if (!reported)
				report("failed", null, error instanceof Error ? error.message : String(error));

			throw error;
		}
	}

	// Progress is described in the words the remote human needs to follow along, and nothing more: the tool's
	// arguments and results stay in the session that ran them.
	Describe(payload)
	{
		switch (payload.state)
		{
			case "working":
			{
				const names = payload.tools?.length ? ` (${payload.tools.join(", ")})` : "";
				return `is working: ${payload.steps} step${payload.steps === 1 ? "" : "s"} so far${names}`;
			}
			case "turn_ended":
			{
				return "finished a turn, which is not the same as finishing the task";
			}
			case "task_completed":
			{
				return "finished the task";
			}
			default:
			{
				return `reported ${payload.state}`;
			}
		}
	}

	async OnEvent(event)
	{
		if (!this.Bound || event.agentId || this.m_seen.has(event.id))
			return;

		this.m_seen.add(event.id);
		const data = event.data;
		if (this.m_role === "proxy")
		{
			await this.OnProxyEvent(event, data);
			return;
		}

		switch (event.type)
		{
			case "assistant.turn_start":
			{
				this.m_turn = data.turnId;
				break;
			}
			case "assistant.message":
			{
				const task = this.m_tasks.get(data.originatingMessageId);
				if (data.turnId)
					this.m_turns.set(data.turnId, task ?? null);

				if (task && data.content)
					await this.Send("reply", task, { prompt: data.content });

				break;
			}
			case "tool.execution_start":
			{
				const task = this.m_turns.get(data.turnId);
				if (!task)
					break;

				// Only the tool's name and how many have run are exported. Arguments and results would carry the
				// session's own content to a machine that was never given it.
				this.m_tools.set(data.toolCallId, task);
				await this.Progress(task, data.toolName);
				break;
			}
			case "assistant.turn_end":
			{
				if (this.m_turn === data.turnId)
					this.m_turn = null;

				break;
			}
			case "session.idle":
			{
				// Idle follows every queued model/tool turn and any attached background work, so every admitted
				// remote task is complete when this event arrives.
				const tasks = [...new Set(this.m_tasks.values())];
				for (const task of tasks)
					await this.Send("status", task, { state: "task_completed", aborted: data.aborted === true });

				this.m_tasks.clear();
				this.m_turns.clear();
				this.m_tools.clear();
				this.m_progress.clear();
				break;
			}
			case "user_input.requested":
			case "permission.requested":
			case "exit_plan_mode.requested":
			case "elicitation.requested":
			{
				await this.OnHumanRequest(event, data);
				break;
			}
			case "user_input.completed":
			case "permission.completed":
			case "exit_plan_mode.completed":
			case "elicitation.completed":
			{
				const request = this.m_requests.get(data.requestId);
				if (!request)
					break;

				// The worker's own UI answered first. Telling the proxy lets it retire a mirror that can no
				// longer be accepted, rather than leaving a form on screen that would be refused.
				this.m_requests.delete(data.requestId);
				await this.Send("status", request.task, { state: "request_resolved", request_id: data.requestId, reason: "answered_here" });
				break;
			}
			case "session.shutdown":
			{
				this.Detach();
				break;
			}
			default:
			{
				break;
			}
		}
	}

	// A step count with the tool names is enough for the remote human to see the session is alive and roughly
	// what it is doing. Sending one message per tool call would be noise, so they are batched per turn.
	async Progress(task, tool_name)
	{
		const seen = this.m_progress.get(task) ?? { steps: 0, tools: [] };
		seen.steps += 1;
		if (tool_name && !seen.tools.includes(tool_name))
			seen.tools.push(tool_name);

		this.m_progress.set(task, seen);
		await this.Send("status", task, { state: "working", steps: seen.steps, tools: seen.tools.slice(-5) });
	}

	// A request the worker's runtime is waiting on. It is exported so the remote human can answer it, but the
	// worker's own runtime remains the only thing that can accept an answer.
	async OnHumanRequest(event, data)
	{
		if (data.resolvedByHook)
			return;

		const tool_id = data.toolCallId ?? data.permissionRequest?.toolCallId;
		const task = tool_id ? this.m_tools.get(tool_id) : this.m_turns.get(this.m_turn);
		if (!task)
		{
			// Exporting a request that cannot be tied to shared work would show a remote human something from a
			// conversation they were never given.
			await this.m_session.log("Satelite could not tell which task from the controlling machine this question belongs to, so it was not sent there. Answer it here.", { level: "warning" });
			return;
		}

		MirrorForm(event.type, data);
		const hash = RequestHash(event.type, data);
		this.m_requests.set(data.requestId, { type: event.type, data, hash, task });
		await this.Send("request", task, { type: event.type, data, hash });
	}

	async OnProxyEvent(event, data)
	{
		if (event.type === "session.shutdown")
		{
			this.Detach();
			return;
		}

		if (event.type !== "elicitation.requested")
			return;

		// The mirror's own identifier is not known until the form appears, and it is what allows the form to be
		// withdrawn if the worker resolves the request first.
		for (const [request_id, mirror] of this.m_mirrors)
		{
			if (!data.message?.startsWith(`[Satelite ${request_id}]\n`))
				continue;

			mirror.local_id = data.requestId;
			if (mirror.resolved)
				await this.Withdraw(mirror);
		}
	}

	// Shows the worker's question in the proxy session. The answer is only a proposal: it is sent back and the
	// worker's runtime decides, so this never reports the request as answered.
	async Mirror(message_id, message, report)
	{
		if (this.m_role !== "proxy")
			throw new Error("Only the proxy can mirror the other session's questions.");

		const request = message.payload;
		if (RequestHash(request.type, request.data) !== request.hash)
			throw new Error("The question does not match the revision it was sent with.");

		const form = MirrorForm(request.type, request.data);

		// The same request can arrive twice when unacknowledged work is replayed after a reconnect. The form is
		// already on screen, so showing a second one would ask the human the same question twice; the delivery
		// is still settled, because leaving it outstanding would hold it on the bridge forever.
		if (this.m_mirrors.has(request.data.requestId))
		{
			report("handled");
			return;
		}

		const mirror = { message, request, resolved: false, local_id: null };
		this.m_mirrors.set(request.data.requestId, mirror);

		// The form is shown outside the event queue so that a worker-side resolution arriving meanwhile can
		// invalidate it while it is still open.
		void this.Show(mirror, form, report).catch(error => this.Report(error));
	}

	async Show(mirror, form, report)
	{
		if (!this.m_session.capabilities.ui?.elicitation)
			throw new Error("This session cannot show questions from the other machine.");

		const result = await this.m_session.ui.elicitation({
			...form, message: `[Satelite ${mirror.request.data.requestId}]\n${form.message}`,
		});

		await this.Schedule(async () =>
		{
			if (!mirror.resolved && result.action === "accept")
			{
				DecisionArguments(mirror.request.type, mirror.request.data, result);
				await this.Send("decision", mirror.message, { ui_result: result }, {
					decision: { runtime_request_id: mirror.request.data.requestId, request_hash: mirror.request.hash },
					reply_to_id: mirror.message.message_id,
				});
				await this.m_session.log("Satelite sent your answer to the other machine. It is not accepted until that session's runtime confirms it.");
			}

			report("handled");
		});
	}

	// An answer from the proxy is offered to this session's runtime, which is the only thing that can accept it.
	// A stale or altered answer is refused here rather than being handed to the runtime.
	async Decide(message, report)
	{
		if (this.m_role !== "worker")
			throw new Error("Only the worker can answer its own runtime.");

		const reference = message.decision;
		const request = this.m_requests.get(reference?.runtime_request_id);
		if (!request || request.hash !== reference.request_hash)
		{
			await this.Send("status", { task_id: message.task_id }, {
				state: "request_resolved", request_id: reference?.runtime_request_id, reason: "stale_or_unknown",
			});
			report("handled");
			return;
		}

		const args = DecisionArguments(request.type, request.data, message.payload.ui_result);
		const result = await ResolveRequest(this.m_session, request.type, args);
		this.m_requests.delete(reference.runtime_request_id);

		// The delivery is settled as soon as the runtime has ruled on the answer. Telling the other machine
		// what happened is separate work that is held and retried, and must not reopen a settled outcome.
		report("handled");
		await this.Send("status", request.task, {
			state: "request_resolved", request_id: reference.runtime_request_id,
			reason: result.success === true ? "accepted" : "no_longer_pending",
		});
	}

	// The worker's runtime has ruled on a request, so any form still showing it here is inert. Marking the
	// mirror settles the race with a form that has not appeared yet: OnProxyEvent withdraws it on arrival.
	async Resolved(payload)
	{
		if (payload.state !== "request_resolved")
			return;

		const mirror = this.m_mirrors.get(payload.request_id);
		if (!mirror || mirror.resolved)
			return;

		mirror.resolved = true;
		await this.Withdraw(mirror);
	}

	// Retires a mirror the worker has already resolved. Without the local identifier the form cannot be taken
	// off the screen, so the human is told it is inert rather than being left to answer something ignored.
	async Withdraw(mirror)
	{
		if (mirror.local_id)
		{
			await this.m_session.rpc.ui.handlePendingElicitation({ requestId: mirror.local_id, result: { action: "cancel" } });
			return;
		}

		await this.m_session.log(`Satelite: the question ${mirror.request.data.requestId} was answered on the other machine. Any answer to the form still on screen is ignored.`);
	}
}
