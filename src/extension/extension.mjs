import { joinSession } from "@github/copilot-sdk/extension";
import { readFile } from "node:fs/promises";
import { z } from "zod";
import { BridgeLink } from "./link.mjs";
import { SessionRuntime } from "./runtime.mjs";
import { Tools } from "./tools.mjs";

// The bridge writes this file when it registers a session, and the token in it is good for one connection.
// Without it the extension does nothing at all, so an unregistered session is never reachable.
const config = z.object({
	pipe_name: z.string().min(1),
	bootstrap_token: z.string().min(1),
	expected_session_id: z.string().min(1),
	instance_id: z.string().min(1),
	peer_device_id: z.string().min(1),
	role: z.enum(["proxy", "worker"]),
}).strict().parse(JSON.parse(await readFile(new URL("./config.json", import.meta.url), "utf8")));

let session;
let runtime;
let bridge;

// The handlers run before the session is known to be the configured one, so each checks rather than assuming
// the surrounding wiring got there first.
const tools = Tools.map(tool => ({
	...tool,
	handler: async (args, invocation) =>
	{
		if (!runtime || invocation.sessionId !== config.expected_session_id)
			throw new Error("This extension only serves the session it was configured for.");

		switch (tool.name)
		{
			case "satelite_status":
			{
				const status = await bridge.Request("status", {});
				return { resultType: "success", textResultForLlm: JSON.stringify(status) };
			}
			case "satelite_share":
			{
				// Sharing is what lets another machine send work here, so it is the human's decision and not
				// something the model can arrange on its own.
				const accepted = await session.ui.confirm(`Share this session with the paired machine as "${args.label}"? The other machine will be able to send it tasks, and its questions can be answered from either machine.`);
				if (!accepted)
					return { resultType: "rejected", textResultForLlm: "Sharing declined." };

				const share = await bridge.Request("share", {
					worker: { session_id: config.expected_session_id, instance_id: config.instance_id },
					peer_device_id: config.peer_device_id, label: args.label,
				});
				return { resultType: "success", textResultForLlm: `Shared. The other machine can bind to ${share.share_id}.` };
			}
			case "satelite_send":
			{
				if (!runtime.Bound)
					throw new Error("This session is not connected to a session on the other machine yet.");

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
if (session.sessionId !== config.expected_session_id)
	throw new Error(`This extension is configured for session ${config.expected_session_id}, not ${session.sessionId}.`);

const link = new BridgeLink(config);

// Every connection, including one that replaces a dropped pipe, is wired the same way. The runtime outlives
// the connection so that work produced during an outage is still waiting to be sent when it returns.
link.OnAttach(async client =>
{
	bridge = client;
	client.OnDelivery((message_id, message) => void runtime.Schedule(() => runtime.Deliver(message_id, message)).catch(() => {}));

	if (runtime === undefined)
	{
		runtime = new SessionRuntime(session, client, config.role);
		session.on(event => void runtime.Schedule(() => runtime.OnEvent(event)).catch(() => {}));
		return;
	}

	await runtime.Rebind(client);
	await session.log("Satelite reconnected to the bridge. Anything produced while it was away has been sent.");
});

// Without a renewal token the session cannot prove itself again, so it says so plainly rather than appearing
// to be sharing when nothing it produces can leave this machine.
link.OnGone(error => void session.log(
	`Satelite lost its bridge connection and cannot re-establish it (${error.message}). Re-add this session from the tray application to share it again.`,
	{ level: "error" }));

await link.Start();

process.once("SIGTERM", () =>
{
	link.Stop();
	process.exit(0);
});

await session.log("Satelite is connected. This session shares nothing until you share it.");
