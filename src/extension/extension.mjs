import { joinSession } from "@github/copilot-sdk/extension";
import { randomUUID } from "node:crypto";
import { userInfo } from "node:os";
import { Identify } from "./identity.mjs";
import { BridgeLink } from "./link.mjs";
import { SessionRuntime } from "./runtime.mjs";
import { Tools } from "./tools.mjs";

// The bridge cannot know a session before it exists, so the session names itself on connect instead of being
// handed an identity in advance. The instance identifier is fresh each run, which is what lets the bridge
// retire anything held by an earlier run of the same session.
const identity = {
	pipe_name: `CopilotSatelite.${userInfo().username}`,
	session: { session_id: null, instance_id: randomUUID().replaceAll("-", "") },
};

let session;
let host_session_id;
let runtime;
let bridge;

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
				return { resultType: "success", textResultForLlm: JSON.stringify(status) };
			}
			case "satelite_share":
			{
				const status = await bridge.Request("status", {});
				if (!status.device_id)
					return Refuse("This machine is not paired with another one yet, so there is nobody to share with.");

				// Sharing is what lets another machine send work here, so it is the human's decision and not
				// something the model can arrange on its own.
				const accepted = await session.ui.confirm(`Share this session with the paired machine as "${args.label}"? The other machine will be able to send it tasks, and its questions can be answered from either machine.`);
				if (!accepted)
					return { resultType: "rejected", textResultForLlm: "Sharing declined." };

				const share = await bridge.Request("share", {
					worker: identity.session, peer_device_id: status.device_id, label: args.label,
				});

				// Being offered to another machine is what makes this session the worker, and it cannot later
				// also drive one.
				runtime.AdoptRole("worker");
				return { resultType: "success", textResultForLlm: `Shared. The other machine can bind to ${share.share_id}.` };
			}
			case "satelite_send":
			{
				if (!runtime.Bound)
					return Refuse("This session is not connected to a session on the other machine yet.");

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

session = await joinSession({ tools });
host_session_id = session.sessionId;
identity.session.session_id = Identify(host_session_id);

const link = new BridgeLink(identity);

// Every connection, including one that replaces a dropped pipe, is wired the same way. The runtime outlives
// the connection so that work produced during an outage is still waiting to be sent when it returns.
link.OnAttach(async client =>
{
	bridge = client;
	client.OnDelivery((message_id, message) => void runtime.Schedule(() => runtime.Deliver(message_id, message)).catch(() => {}));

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
link.OnGone(error => void session.log(
	`Satelite lost its bridge connection and cannot re-establish it (${error.message}). Start the Satelite tray application, then restart this session to share it again.`,
	{ level: "error" }));

await link.Start();

process.once("SIGTERM", () =>
{
	link.Stop();
	process.exit(0);
});
