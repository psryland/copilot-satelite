import { joinSession } from "@github/copilot-sdk/extension";
import { randomUUID } from "node:crypto";
import { userInfo } from "node:os";
import { Identify } from "./identity.mjs";
import { BridgeLink } from "./link.mjs";
import { PeerDeviceId } from "./peer-status.mjs";
import { SessionRuntime } from "./runtime.mjs";
import { RemoteModelId, RemoteModelMode, RemoteModelProvider, RemoteModelSelection, RemoteProviderName } from "./remote-provider.mjs";
import { Tools } from "./tools.mjs";

// The bridge cannot know a session before it exists, so the session names itself on connect instead of being
// handed an identity in advance. The instance identifier is fresh each run, which is what lets the bridge
// retire anything held by an earlier run of the same session.
const identity = {
	pipe_name: `CopilotSatelite.${userInfo().username}`,
	session: { session_id: null, instance_id: randomUUID().replaceAll("-", "") },
	host_session_id: null,
};

let session;
let host_session_id;
let runtime;
let bridge;
let remote_model_mode;

// The provider is registered as part of joining the foreground session, so no user model configuration is
// required. Its request handler becomes usable after the session binds to a worker.
const remote_provider = new RemoteModelProvider(prompt =>
{
	if (!runtime)
		throw new Error("The Satelite runtime is not ready.");

	return runtime.RequestRemote(prompt);
});
await remote_provider.Start();

// Connects this session to one live offer after either its user or the tray has selected it.
async function ConnectToOffer(offer, confirm)
{
	if (runtime.Role === "worker")
		throw new Error("This session is already shared with another machine and cannot also drive another session.");

	if (runtime.Bound)
	{
		const status = await bridge.Request("status", {});
		const binding = status.bindings.find(candidate => candidate.binding_id === runtime.BindingId);
		if (binding?.state === "active")
			throw new Error("This session is already connected to a session on the other machine.");

		runtime.Detach();
		await remote_model_mode.Restore();
	}

	if (confirm)
	{
		const accepted = await session.ui.confirm(
			`Connect this session to "${offer.label}" on the paired machine? This session will be able to send it tasks and receive its replies and questions.`);
		if (!accepted)
			return false;
	}

	await remote_model_mode.Activate();
	try
	{
		const result = await bridge.Request("bind", {
			share_id: offer.share_id,
			proxy: identity.session,
		});
		runtime.Attach(result.binding.binding_id, result.binding.worker, "proxy");
		return true;
	}
	catch (error)
	{
		await remote_model_mode.Restore();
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
					await remote_model_mode.Restore();
				}

				return { resultType: "success", textResultForLlm: JSON.stringify(status) };
			}
			case "satelite_share":
			{
				if (runtime.Role === "proxy")
					return Refuse("This session is already acting as the proxy for another session and cannot also be shared as a worker.");

				const status = await bridge.Request("status", {});
				const peer_device_id = PeerDeviceId(status);
				if (!peer_device_id)
					return Refuse("This machine is not connected to its paired machine yet, so there is nobody to share with.");

				// Sharing is what lets another machine send work here, so it is the human's decision and not
				// something the model can arrange on its own.
				const accepted = await session.ui.confirm(`Share this session with the paired machine as "${args.label}"? The other machine will be able to send it tasks, and its questions can be answered from either machine.`);
				if (!accepted)
					return { resultType: "rejected", textResultForLlm: "Sharing declined." };

				const share = await bridge.Request("share", {
					worker: identity.session, peer_device_id, label: args.label,
				});

				// Being offered to another machine is what makes this session the worker, and it cannot later
				// also drive one.
				runtime.AdoptRole("worker");
				return { resultType: "success", textResultForLlm: `Shared. The other machine can bind to ${share.share_id}.` };
			}
			case "satelite_offers":
			{
				if (runtime.Role === "worker")
					return Refuse("This session is already shared as a worker and cannot also drive another session.");

				const result = await bridge.Request("offers", {});
				return {
					resultType: "success",
					textResultForLlm: result.offers.length === 0
						? "The paired machine is not currently offering any sessions."
						: JSON.stringify(result.offers),
				};
			}
			case "satelite_bind":
			{
				if (runtime.Role === "worker")
					return Refuse("This session is already shared as a worker and cannot also drive another session.");

				// Refreshing immediately before confirmation prevents a stale label or withdrawn offer from
				// being presented as something the human can still choose.
				const result = await bridge.Request("offers", {});
				const offer = result.offers.find(candidate => candidate.share_id === args.share_id);
				if (!offer)
					return Refuse("That shared session is no longer being offered.");

				if (!await ConnectToOffer(offer, true))
					return { resultType: "rejected", textResultForLlm: "Connection declined." };

				return { resultType: "success", textResultForLlm: `Connected to "${offer.label}".` };
			}
			case "satelite_send":
			{
				if (!runtime.Bound)
					return Refuse("This session is not connected to a session on the other machine yet.");

				const status = await bridge.Request("status", {});
				const binding = status.bindings.find(candidate => candidate.binding_id === runtime.BindingId);
				if (!binding || binding.state !== "active")
				{
					runtime.Detach();
					await remote_model_mode.Restore();
					return Refuse(binding?.reason
						? `This connection is no longer active (${binding.reason}). Bind an offered session before sending more work.`
						: "This connection is no longer known to the bridge. Bind an offered session before sending more work.");
				}

				await runtime.Send("task", null, { prompt: args.prompt });
				return { resultType: "success", textResultForLlm: "Sent. The other session accepting it is not the same as it being done." };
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
	providers: [{
		name: RemoteProviderName,
		type: "openai",
		wireApi: "completions",
		baseUrl: remote_provider.BaseUrl,
	}],
	models: [{
		id: RemoteModelId,
		provider: RemoteProviderName,
		wireModel: RemoteModelId,
		modelId: "gpt-5.4-mini",
		name: "Satelite Remote Session",
		maxPromptTokens: 128000,
		maxContextWindowTokens: 128000,
		maxOutputTokens: 32768,
		capabilities: { supports: { vision: false, reasoningEffort: false } },
	}],
});
host_session_id = session.sessionId;
remote_model_mode = new RemoteModelMode(session);
identity.session.session_id = Identify(host_session_id);
identity.host_session_id = host_session_id;

const link = new BridgeLink(identity);

// Every connection, including one that replaces a dropped pipe, is wired the same way. The runtime outlives
// the connection so that work produced during an outage is still waiting to be sent when it returns.
link.OnAttach(async client =>
{
	bridge = client;
	client.OnDelivery((message_id, message) => void runtime.Schedule(() =>
	{
		// The worker learns the binding from the first bridge-authorized delivery. Until then the share grants
		// the peer an opportunity to bind, but there is no counterpart for replies to target.
		if (!runtime.Bound && runtime.Role === "worker" && message.kind === "task")
			runtime.Attach(message.binding_id, message.source, "worker");

		return runtime.Deliver(message_id, message);
	}).catch(() => {}));
	client.OnConnect(offer => runtime.Schedule(async () =>
	{
		await ConnectToOffer(offer, false);
		await session.log(`Satelite connected this session to "${offer.label}" on ${offer.peer_name}.`);
	}));

	if (runtime === undefined)
	{
		runtime = new SessionRuntime(session, client);
		session.on(event => void runtime.Schedule(() => runtime.OnEvent(event)).catch(() => {}));
		await session.log("Satelite is connected. This session shares nothing until you share it.");
		return;
	}

	await runtime.Rebind(client);
	await session.log("Satelite reconnected to the bridge. Anything produced while it was away has been sent.");
});

// Reconnecting needs nothing but the tray application running, so it says plainly that nothing this session
// produces can leave the machine until that is true again, rather than appearing to still be sharing.
link.OnGone(error => void runtime.Schedule(async () =>
{
	runtime.Detach();
	await remote_model_mode.Restore();
	await session.log(
		`Satelite lost its bridge connection and cannot re-establish it (${error.message}). Start the Satelite tray application, then restart this session to share it again.`,
		{ level: "error" });
}));

await link.Start();

process.once("SIGTERM", () =>
{
	link.Stop();
	void remote_provider.Dispose().finally(() => process.exit(0));
});
