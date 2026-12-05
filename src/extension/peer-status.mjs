// Chooses which connected machine a request is for, from the bridge status contract. 'name' is the machine name a caller
// gave, or empty when it gave none. Returns '{ machine }' on success, or '{ reason }' explaining why no machine was chosen.
export function ChooseMachine(status, name)
{
	// Only machines with a link now can be offered anything.
	const machines = status.machines ?? [];
	if (machines.length === 0)
		return { reason: "This machine is not connected to any paired machine yet, so no other machine can be allowed control." };

	// A named machine must be one of the connected ones. Names are Windows computer names, which ignore case.
	if (name)
	{
		const machine = machines.find(candidate => candidate.name.toLowerCase() === name.toLowerCase());
		return machine
			? { machine }
			: { reason: `"${name}" is not a connected machine. Connected machines: ${machines.map(candidate => candidate.name).join(", ")}.` };
	}

	// Without a name, the choice is only clear when there is a single machine.
	if (machines.length === 1)
		return { machine: machines[0] };

	return { reason: `Several machines are connected (${machines.map(candidate => candidate.name).join(", ")}). Say which one should be allowed control.` };
}
