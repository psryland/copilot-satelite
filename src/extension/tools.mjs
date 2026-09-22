// The tool surface a shared session exposes to its own agent. Answering another machine's question is
// deliberately absent: a human decision is never something the model can submit on a human's behalf.
export const Tools = [
	{
		name: "satelite_status",
		description: "Report whether the other machine is reachable and what shared conversations this session has. Sends nothing.",
		parameters: { type: "object", properties: {}, additionalProperties: false },
	},
	{
		name: "satelite_share",
		description: "Ask the human to share this session with the paired machine, so the session there can send it work.",
		parameters: {
			type: "object",
			properties: { label: { type: "string", minLength: 1, maxLength: 200 } },
			required: ["label"],
			additionalProperties: false,
		},
	},
	{
		name: "satelite_send",
		description: "Send a task or follow-up to the shared session on the other machine. Acceptance is not completion.",
		parameters: {
			type: "object",
			properties: { prompt: { type: "string", minLength: 1, maxLength: 16000 } },
			required: ["prompt"],
			additionalProperties: false,
		},
	},
];
