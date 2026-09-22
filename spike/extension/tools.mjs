// A fixed tool surface avoids publishing human-decision submission as an agent-callable operation.
export const Tools = [
	{
		name: "satelite_spike_status",
		description: "Inspect this disposable session's local and paired bridge metadata. Does not submit work.",
		parameters: { type: "object", properties: {}, additionalProperties: false },
	},
	{
		name: "satelite_spike_activate",
		description: "Ask the human to activate this disposable session for the paired two-PC spike. Replaces any older registration on this bridge.",
		parameters: { type: "object", properties: {}, additionalProperties: false },
	},
	{
		name: "satelite_spike_send",
		description: "Queue a harmless task or follow-up in the explicitly activated paired test session. Acceptance is not completion.",
		parameters: { type: "object", properties: { prompt: { type: "string", minLength: 1, maxLength: 16000 } }, required: ["prompt"], additionalProperties: false },
	},
];
