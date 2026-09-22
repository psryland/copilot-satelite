// The fields the bridge writes, and what each must be. Every one is required and must be a non-empty
// string, except the role, which names one of the two sides of a relay.
const Fields = {
	pipe_name: null,
	bootstrap_token: null,
	expected_session_id: null,
	instance_id: null,
	peer_device_id: null,
	role: ["proxy", "worker"],
};

// Checks a parsed configuration and returns it, or throws explaining what is wrong with it.
// Unknown fields are refused rather than ignored, because a field the bridge thinks it is
// sending and this extension silently drops would be a fault that never announces itself.
export function ReadConfig(value)
{
	if (value === null || typeof value !== "object" || Array.isArray(value))
		throw new Error("The session configuration is not an object.");

	const unknown = Object.keys(value).filter(name => !(name in Fields));
	if (unknown.length !== 0)
		throw new Error(`The session configuration has fields this extension does not understand: ${unknown.join(", ")}.`);

	for (const [name, allowed] of Object.entries(Fields))
	{
		const field = value[name];
		if (typeof field !== "string" || field.length === 0)
			throw new Error(`The session configuration needs '${name}' to be a non-empty string.`);

		if (allowed !== null && !allowed.includes(field))
			throw new Error(`The session configuration needs '${name}' to be one of ${allowed.join(" or ")}, not '${field}'.`);
	}

	return value;
}
