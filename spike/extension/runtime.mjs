import { NewId } from "./bridge-client.mjs";
import { DecisionArguments, MirrorForm, RequestHash, ResolveRequest } from "./decisions.mjs";

// An explicitly activated disposable session is the only SDK boundary in the harness.
export class RelayRuntime
{
	constructor(session, bridge, registration, role)
	{
		if (!["proxy", "worker"].includes(role))
			throw new Error("Configure role as proxy or worker.");

		this.m_session = session;
		this.m_bridge = bridge;
		this.m_registration = registration;
		this.m_role = role;
		this.m_active = false;
		this.m_faulted = false;
		this.m_tail = Promise.resolve();
		this.m_operations = [];
		this.m_tasks = new Map();
		this.m_turns = new Map();
		this.m_tools = new Map();
		this.m_requests = new Map();
		this.m_mirrors = new Map();
		this.m_seen = new Set();
		this.m_turn = null;
		this.m_last_error = null;
	}

	// Serializing callbacks also handles assistant events emitted before send() returns its correlation ID.
	Schedule(action)
	{
		const next = this.m_tail.then(async () =>
		{
			if (this.m_faulted)
				throw new Error("Spike journal failed; reactivate with a fresh extension instance.");

			return action();
		});
		this.m_tail = next.catch(error => this.Report(error));
		return next;
	}

	async Report(error)
	{
		const message = error instanceof Error ? error.message : String(error);
		if (message !== this.m_last_error)
		{
			this.m_last_error = message;
			await this.m_session.log(`Satelite spike: ${message}`, { level: "error" });
		}
	}

	async Save()
	{
		try
		{
			await this.m_bridge.Save(`extension-${this.m_registration.instance_id}.json`, {
				registration: this.m_registration, operations: this.m_operations,
				tasks: [...this.m_tasks], requests: [...this.m_requests],
			});
		}
		catch (error)
		{
			this.m_faulted = true;
			throw error;
		}
	}

	async Queue(route, body)
	{
		if (this.m_operations.length >= 256)
			throw new Error("Extension spool full; stop the spike and preserve evidence.");

		this.m_operations.push({ route, body });
		await this.Save();
	}

	async Emit(kind, task, payload)
	{
		await this.Queue("/local/send", {
			registration: this.m_registration, target: task.source, id: NewId(), kind,
			related_id: task.id, payload,
		});
	}

	async Tick()
	{
		if (!this.m_active)
			return;

		await this.m_bridge.Request("/local/heartbeat", this.m_registration);
		while (this.m_operations.length)
		{
			const operation = this.m_operations[0];
			await this.m_bridge.Request(operation.route, operation.body);
			this.m_operations.shift();
			await this.Save();
		}
		const delivery = await this.m_bridge.Request("/local/claim", this.m_registration);
		if (delivery)
			await this.Handle(delivery.message);
	}

	async Handle(message)
	{
		try
		{
			switch (message.kind)
			{
				case "task":
				case "reply":
				{
					const expected_role = message.kind === "task" ? "worker" : "proxy";
					if (this.m_role !== expected_role || typeof message.payload.prompt !== "string")
						throw new Error("Wrong role or invalid prompt payload.");

					let sdk_id;
					try
					{
						sdk_id = await this.m_session.send({
							prompt: `[Satelite ${message.kind}; id=${message.id}; related=${message.related_id ?? "none"}]\n${message.payload.prompt}`,
							source: "agent-copilot-satelite", mode: "enqueue",
						});
					}
					catch (error)
					{
						await this.Queue("/local/complete", { registration: this.m_registration, id: message.id,
							state: "admission_unknown", detail: "SDK send failed; do not automatically resubmit." });
						throw error;
					}
					if (message.kind === "task")
						this.m_tasks.set(sdk_id, message);

					await this.Queue("/local/complete", { registration: this.m_registration, id: message.id, state: "admitted", sdk_message_id: sdk_id });
					return;
				}
				case "request":
				{
					if (this.m_role !== "proxy")
						throw new Error("Only the proxy can mirror worker requests.");

					const request = message.payload;
					if (RequestHash(request.type, request.data) !== request.hash)
						throw new Error("Request hash mismatch.");

					MirrorForm(request.type, request.data);
					if (!this.m_mirrors.has(request.data.requestId))
					{
						const mirror = { message, request, resolved: false, local_id: null };
						this.m_mirrors.set(request.data.requestId, mirror);
						void this.ShowMirror(mirror).catch(error => this.Schedule(async () =>
						{
							await this.Queue("/local/complete", { registration: this.m_registration, id: message.id,
								state: "failed", detail: error instanceof Error ? error.message : String(error) });
							await this.Report(error);
						})).catch(error => this.Report(error));
					}
					return;
				}
				case "decision":
				{
					if (this.m_role !== "worker")
						throw new Error("Only the worker can submit a decision to its runtime.");

					const request = this.m_requests.get(message.payload.request_id);
					if (!request || request.hash !== message.payload.hash || request.task.id !== message.related_id)
					{
						await this.Emit("resolution", { id: message.related_id, source: message.source },
							{ request_id: message.payload.request_id, accepted: false, reason: "stale_or_unknown" });
						break;
					}
					const args = DecisionArguments(request.type, request.data, message.payload.ui_result);
					const result = await ResolveRequest(this.m_session, request.type, args);
					await this.Emit("resolution", request.task, {
						request_id: request.data.requestId, accepted: result.success === true,
						reason: result.success ? "runtime_accepted" : "no_longer_pending",
					});
					this.m_requests.delete(request.data.requestId);
					break;
				}
				case "resolution":
				{
					const mirror = this.m_mirrors.get(message.payload.request_id);
					if (mirror && mirror.message.related_id === message.related_id)
					{
						mirror.resolved = true;
						if (mirror.local_id)
							await this.m_session.rpc.ui.handlePendingElicitation({ requestId: mirror.local_id, result: { action: "cancel" } });
						else
							// Without the local request ID there is no supported way to withdraw the form, so warn that it is now inert.
							await this.m_session.log(`Satelite mirror ${message.payload.request_id} was resolved elsewhere but could not be withdrawn; any answer to the form still on screen is ignored.`);
					}
					await this.m_session.log(`Satelite request ${message.payload.request_id}: ${message.payload.reason ?? "resolved on worker"}.`);
					break;
				}
				case "status":
				{
					await this.m_session.log(`Satelite task ${message.related_id}: ${message.payload.state}.`);
					break;
				}
				default:
				{
					throw new Error("Unsupported envelope kind.");
				}
			}
			await this.Queue("/local/complete", { registration: this.m_registration, id: message.id, state: "handled" });
		}
		catch (error)
		{
			// A failed send may have been admitted; never overwrite its ambiguity record with a generic failure.
			if (!this.m_operations.some(x => x.route === "/local/complete" && x.body.id === message.id))
				await this.Queue("/local/complete", { registration: this.m_registration, id: message.id, state: "failed",
					detail: error instanceof Error ? error.message : String(error) });

			throw error;
		}
	}

	// Human UI runs outside the event queue so a native completion can invalidate it while it is open.
	async ShowMirror(mirror)
	{
		if (!this.m_session.capabilities.ui?.elicitation)
			throw new Error("Proxy host does not support human elicitation; M1 two-UI gate is blocked.");

		const form = MirrorForm(mirror.request.type, mirror.request.data);
		const result = await this.m_session.ui.elicitation({
			...form, message: `[Satelite mirror ${mirror.request.data.requestId}]\n${form.message}`,
		});
		await this.Schedule(async () =>
		{
			if (!mirror.resolved && result.action === "accept")
			{
				DecisionArguments(mirror.request.type, mirror.request.data, result);
				await this.Queue("/local/send", {
					registration: this.m_registration, target: mirror.message.source, id: NewId(), kind: "decision",
					related_id: mirror.message.related_id,
					payload: { request_id: mirror.request.data.requestId, hash: mirror.request.hash, ui_result: result },
				});
				await this.m_session.log("Satelite answer queued; awaiting confirmation from the worker runtime. It is not accepted yet.");
			}
			await this.Queue("/local/complete", { registration: this.m_registration, id: mirror.message.id, state: "handled" });
		});
	}

	async OnEvent(event)
	{
		if (!this.m_active || event.agentId || this.m_seen.has(event.id))
			return;

		this.m_seen.add(event.id);
		const data = event.data;
		if (this.m_role === "proxy")
		{
			// The proxy observes no worker traffic, so record event types to distinguish a missing event from an unmatched one.
			await this.m_bridge.Evidence(event.type, { event_id: event.id });
			if (event.type === "elicitation.requested")
			{
				for (const [request_id, mirror] of this.m_mirrors)
				{
					if (data.message?.startsWith(`[Satelite mirror ${request_id}]\n`))
					{
						mirror.local_id = data.requestId;
						if (mirror.resolved)
							await this.m_session.rpc.ui.handlePendingElicitation({ requestId: data.requestId, result: { action: "cancel" } });
					}
				}
			}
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
					await this.Emit("reply", task, { prompt: data.content, sdk_message_id: data.messageId });

				break;
			}
			case "tool.execution_start":
			{
				const task = this.m_turns.get(data.turnId);
				if (task)
					this.m_tools.set(data.toolCallId, task);

				break;
			}
			case "assistant.turn_end":
			{
				const task = this.m_turns.get(data.turnId);
				if (task)
					await this.Emit("status", task, { state: "turn_ended_not_task_success" });

				if (this.m_turn === data.turnId)
					this.m_turn = null;

				break;
			}
			case "user_input.requested":
			case "permission.requested":
			case "exit_plan_mode.requested":
			case "elicitation.requested":
			{
				if (data.resolvedByHook)
					break;

				const tool_id = data.toolCallId ?? data.permissionRequest?.toolCallId;
				const task = tool_id ? this.m_tools.get(tool_id) : this.m_turns.get(this.m_turn);
				if (!task)
				{
					await this.m_bridge.Evidence("request_unattributed", { event_type: event.type, request_id: data.requestId });
					await this.m_session.log("Satelite did not export an uncorrelated human request. Answer locally; this is an M1 correlation finding.", { level: "warning" });
					break;
				}
				MirrorForm(event.type, data);
				const request = { type: event.type, data, hash: RequestHash(event.type, data), task };
				this.m_requests.set(data.requestId, request);
				await this.Emit("request", task, { type: request.type, data, hash: request.hash });
				break;
			}
			case "user_input.completed":
			case "permission.completed":
			case "exit_plan_mode.completed":
			case "elicitation.completed":
			{
				const request = this.m_requests.get(data.requestId);
				if (request)
				{
					await this.Emit("resolution", request.task, { request_id: data.requestId, reason: "worker_runtime_completed", result: data });
					this.m_requests.delete(data.requestId);
					await this.Save();
				}
				break;
			}
			case "session.idle":
			case "session.error":
			case "session.shutdown":
			{
				await this.m_bridge.Evidence(event.type, { event_id: event.id });
				if (event.type === "session.shutdown")
					this.m_active = false;

				break;
			}
			default:
			{
				break;
			}
		}
	}
}
