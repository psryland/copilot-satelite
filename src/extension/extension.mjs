import { joinSession } from "@github/copilot-sdk/extension";
import { readFile } from "node:fs/promises";
import { z } from "zod";
import { BridgeClient } from "./bridge-client.mjs";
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

bridge = await BridgeClient.Connect(config.pipe_name, config.bootstrap_token);
runtime = new SessionRuntime(session, bridge, config.role);

bridge.OnDelivery((message_id, message) => runtime.Schedule(() => runtime.Deliver(message_id, message)).catch(() => {}));
bridge.OnClosed(error => void session.log(`Satelite: the bridge connection ended (${error.message}). Work produced from now on cannot be sent.`, { level: "warning" }));
session.on(event => void runtime.Schedule(() => runtime.OnEvent(event)).catch(() => {}));

process.once("SIGTERM", () =>
{
	bridge.Dispose();
	process.exit(0);
});

await session.log("Satelite is connected. This session shares nothing until you share it.");
