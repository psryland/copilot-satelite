import { joinSession } from "@github/copilot-sdk/extension";
import { userInfo } from "node:os";
import { join } from "node:path";
import { Identify } from "./identity.mjs";
import { ArchiveSession, ListModels, ListRepositories, ListSessionIds, SpawnSession, StartDesktopSession } from "./launch.mjs";
import { BridgeLink } from "./link.mjs";
import { ChooseMachine } from "./peer-status.mjs";
import { SessionRuntime } from "./runtime.mjs";
import { ControllingName, ControlMode, RemoteModel, RemoteModelProvider, RemoteProviderName, RemoteProxyAgent } from "./remote-provider.mjs";
import { Tools } from "./tools.mjs";

// The bridge cannot know a session before it exists, so the session names itself on connect instead of being
// handed an identity in advance. Both identifiers derive from the Copilot session, so a run after a restart is the
// same session to the bridge and keeps its shares and bindings.
const identity = {
	pipe_name: `CopilotSatelite.${userInfo().username}`,
	session: { session_id: null, instance_id: null },
	host_session_id: null,
};

let session;
let host_session_id;
let runtime;
let bridge;
let control_mode;

// The provider is registered as part of joining the foreground session, so no user model configuration is
// required. Its request handler becomes usable after the session binds to a worker.
const remote_provider = new RemoteModelProvider(async remote_request =>
{
	// Refuse forwarding until this extension has an authenticated local bridge connection.
	if (!runtime)
		throw new Error("The Satelite runtime is not ready.");

	// An ended binding must also release proxy mode, without hiding the forwarding error.
	try
	{
		// The worker owns reasoning and tool execution for this request.
		return await runtime.RequestRemote(remote_request);
	}
	finally
	{
		// A temporary peer outage keeps its binding and proxy selections for reconnection.
		if (!runtime.Bound)
			await control_mode.Restore();
	}
});

// Makes this session control one live offer, after either its user or the tray has selected it. The offer names the machine it is on.
async function ConnectToOffer(offer, confirm)
{
	const peer_name = offer.peer_name;
	if (runtime.Role === "worker")
		throw new Error("This session is controlled from another machine, so it cannot also control a session.");

	if (runtime.Bound)
	{
		const status = await bridge.Request("status", {});
		const binding = status.bindings.find(candidate => candidate.binding_id === runtime.BindingId);
		if (binding?.state === "active")
			throw new Error("This session already controls a session on another machine.");

		runtime.Detach();
		await control_mode.Restore();
	}

	if (confirm)
	{
		const accepted = await session.ui.confirm(
			`Control "${offer.label}" on ${peer_name} from this session? Prompts here will run there, its replies and questions will appear here, and this session will be renamed "${ControllingName(peer_name, offer.label)}".`);
		if (!accepted)
			return false;
	}

	await control_mode.Activate(peer_name, offer.label);
	try
	{
		const result = await bridge.Request("bind", {
			share_id: offer.share_id,
			peer_device_id: offer.peer_device_id,
			proxy: identity.session,
		});
		runtime.Attach(result.binding.binding_id, result.binding.worker, "proxy");
		return true;
	}
	catch (error)
	{
		await control_mode.Restore();
		throw error;
	}
}

// The handlers run before the session is known to be the connected one, so each checks rather than assuming
// the surrounding wiring got there first.
// Refusing with an explanation the human will actually see, rather than throwing: the host reports a thrown
// error as an unexplained failure, and the reason a tool would not run is the only useful part of it.
function Refuse(reason)
{
	return { resultType: "failure", textResultForLlm: reason };
}

// Makes the remote model selectable in this session, served by this process's loopback provider.
async function RegisterRemoteModel()
{
	// Provider settings this process serves. The port changes each time the extension starts.
	const provider = {
		name: RemoteProviderName,
		type: "openai",
		wireApi: "completions",
		baseUrl: remote_provider.BaseUrl,
	};

	// The session keeps its registry when the extension restarts (a reload or crash), so the provider from a previous run may still be
	// registered with that run's port. It is updated in place rather than withdrawn, so a session that has the remote model selected keeps it.
	try
	{
		await session.rpc.provider.add({ providers: [provider], models: [RemoteModel] });
	}
	catch (error)
	{
		if (error?.data?.code !== "duplicate_provider")
			throw error;

		await session.rpc.provider.updateProvider({ provider });
		await session.rpc.provider.updateModel({ model: RemoteModel });
	}
}

const tools = Tools.map(tool => ({
	...tool,
	handler: async (args, invocation) =>
	{
		if (!runtime)
			return Refuse("This session is not connected to the Satelite bridge. Start the Satelite tray application, then reload the session.");

		if (invocation.sessionId !== host_session_id)
			return Refuse("This extension only serves the session it connected as.");

		switch (tool.name)
		{
			case "satelite_status":
			{
				const status = await bridge.Request("status", {});
				const binding = status.bindings.find(candidate => candidate.binding_id === runtime.BindingId);
				if (runtime.Bound && (!binding || binding.state !== "active"))
				{
					runtime.Detach();
					await control_mode.Restore();
				}

				return { resultType: "success", textResultForLlm: JSON.stringify(status) };
			}
			case "satelite_allow_control":
			{
				if (runtime.Role === "proxy")
					return Refuse("This session controls a session on another machine, so it cannot also be controlled.");

				const status = await bridge.Request("status", {});
				const choice = ChooseMachine(status, args.machine);
				if (!choice.machine)
					return Refuse(choice.reason);

				// Allowing control is what lets another machine send work here, so it is the human's decision and not
				// something the model can arrange on its own.
				const machine = choice.machine;
				const accepted = await session.ui.confirm(`Let ${machine.name} control this session as "${args.label}"? A Copilot session there will be able to send this session tasks, and its questions can be answered from either machine.`);
				if (!accepted)
					return { resultType: "rejected", textResultForLlm: "Allowing control was declined." };

				const share = await bridge.Request("share", {
					worker: identity.session, peer_device_id: machine.device_id, label: args.label,
				});

				// Being controllable from another machine is what makes this session the worker, and it cannot later
				// also control one.
				runtime.AdoptRole("worker");
				return { resultType: "success", textResultForLlm: `Allowed. A session on ${machine.name} can take control with share_id ${share.share_id}.` };
			}
			case "satelite_controllable":
			{
				if (runtime.Role === "worker")
					return Refuse("This session is controlled from another machine, so it cannot also control a session.");

				const result = await bridge.Request("offers", {});
				return {
					resultType: "success",
					textResultForLlm: result.offers.length === 0
						? "No paired machine is currently allowing this machine to control any sessions."
						: JSON.stringify({ sessions: result.offers.map(offer => ({ share_id: offer.share_id, label: offer.label, machine: offer.peer_name })) }),
				};
			}
			case "satelite_take_control":
			{
				if (runtime.Role === "worker")
					return Refuse("This session is controlled from another machine, so it cannot also control a session.");

				// Refreshing immediately before confirmation prevents a stale label or withdrawn permission from
				// being presented as something the human can still choose.
				const result = await bridge.Request("offers", {});
				const offer = result.offers.find(candidate => candidate.share_id === args.share_id);
				if (!offer)
					return Refuse("That session can no longer be controlled from this machine.");

				if (!await ConnectToOffer(offer, true))
					return { resultType: "rejected", textResultForLlm: "Taking control was declined." };

				return { resultType: "success", textResultForLlm: `This session now controls "${offer.label}" on ${offer.peer_name}.` };
			}
			case "satelite_send":
			{
				if (!runtime.Bound)
					return Refuse("This session does not control a session on the other machine yet.");

				const status = await bridge.Request("status", {});
				const binding = status.bindings.find(candidate => candidate.binding_id === runtime.BindingId);
				if (!binding || binding.state !== "active")
				{
					runtime.Detach();
					await control_mode.Restore();
					return Refuse(binding?.reason
						? `This session no longer controls the other session (${binding.reason}). Take control again before sending more work.`
						: "This session's control is no longer known to the bridge. Take control again before sending more work.");
				}

				await runtime.Send("task", null, { prompt: args.prompt });
				return { resultType: "success", textResultForLlm: "Sent. The controlled session accepting it is not the same as it being done." };
			}
			default:
			{
				throw new Error(`Unsupported tool: ${tool.name}`);
			}
		}
	},
}));

session = await joinSession({
	tools,
	agents: { definitions: [RemoteProxyAgent] },
});

host_session_id = session.sessionId;
identity.session.session_id = Identify(host_session_id);
identity.session.instance_id = identity.session.session_id;
identity.host_session_id = host_session_id;
control_mode = new ControlMode(session, join(process.env.LOCALAPPDATA ?? ".", "CopilotSatelite", "sessions", `${identity.session.session_id}.json`));

const link = new BridgeLink(identity);

// Picks up the role this session held before Copilot restarted, as remembered by the bridge. A session that is already
// attached in this run has nothing to resume, and one that no longer controls anything returns to its own selections.
async function Resume(client)
{
	// Only a session with no role yet in this run can be an earlier run's continuation.
	if (runtime.Role !== null)
		return;

	const resumed = await client.Request("resume", {});
	switch (resumed.role)
	{
		case "proxy":
		{
			await control_mode.Resume(resumed.peer_name, resumed.label);
			runtime.Attach(resumed.binding_id, resumed.counterpart, "proxy");
			await session.log(`Satelite: this session still controls "${resumed.label}" on ${resumed.peer_name ?? "another machine"}.`);
			break;
		}
		case "worker":
		{
			// A worker that was only offered has no proxy to attach to yet.
			await control_mode.Release();
			runtime.AdoptRole("worker");
			if (resumed.binding_id)
				runtime.Attach(resumed.binding_id, resumed.counterpart, "worker");

			break;
		}
		case "none":
		{
			await control_mode.Release();
			break;
		}
		default:
		{
			throw new Error(`Unsupported session role: ${resumed.role}`);
		}
	}
}

// Every connection, including one that replaces a dropped pipe, is wired the same way. The runtime outlives
// the connection so that work produced during an outage is still waiting to be sent when it returns.
link.OnAttach(async client =>
{
	bridge = client;
	client.OnDelivery((message_id, message) => void runtime.Schedule(() => runtime.Deliver(message_id, message)).catch(() => {}));
	client.OnConnect(offer => runtime.Schedule(async () =>
	{
		await ConnectToOffer(offer, false);
		await session.log(`Satelite: this session now controls "${offer.label}" on ${offer.peer_name}.`);
	}));

	// The bridge asks a connected session to start new sessions on its behalf, because only a session can run the app's tools.
	// These do not touch this session's own work, so they are not queued behind it.
	client.OnRepositories(() => ListRepositories(session));
	client.OnModels(() => ListModels(session, RemoteProviderName));
	client.OnSpawn(request => SpawnSession(session, request));
	client.OnArchive(id => ArchiveSession(session, id));
	client.OnSessionInventory(() => ListSessionIds(session));
	client.OnBindingEnded(notice => runtime.Schedule(async () =>
	{
		// A late notice for an earlier binding cannot end a replacement conversation.
		if (runtime.BindingId !== notice.binding_id)
			return;

		// The bridge already fences work. Keep the binding identifiable until restoration succeeds so a failure is retryable.
		await control_mode.Restore();
		runtime.Detach();
		await session.log(`Satelite: binding ended (${notice.reason}). This session is no longer connected to its counterpart.`);
	}));

	if (runtime === undefined)
	{
		runtime = new SessionRuntime(session, client);
		session.on(event => void runtime.Schedule(() => runtime.OnEvent(event)).catch(() => {}));
		await session.log("Satelite is connected. No other machine can control this session until you allow it.");
		void runtime.Schedule(() => Resume(client)).catch(() => {});
		return;
	}

	await runtime.Rebind(client);
	void runtime.Schedule(() => Resume(client)).catch(() => {});
	await session.log("Satelite reconnected to the bridge. Anything produced while it was away has been sent.");
});

// A longer bridge outage is visible, but the binding and selected model remain intact while reconnection keeps
// running in the background.
link.OnGone(error => void runtime.Schedule(async () =>
{
	await session.log(
		`Satelite cannot currently reach its local bridge (${error.message}). Start the Satelite tray application; this session will keep trying to reconnect.`,
		{ level: "error" });
}));

await StartDesktopSession(session, async () =>
{
	// Only desktop sessions serve the forwarding model and register with the tray as possible session creators.
	await remote_provider.Start();

	// Extension connections may not supply models as session options, so the remote model is added to the joined session's registry instead.
	await RegisterRemoteModel();
	await link.Start();
});

process.once("SIGTERM", () =>
{
	link.Stop();
	void remote_provider.Dispose().finally(() => process.exit(0));
});
