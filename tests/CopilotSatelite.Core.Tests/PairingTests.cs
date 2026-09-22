using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

public class PairingTests
{
	// The point of the ceremony: two machines talking directly reach the same number without either being told
	// what it should be.
	[Fact]
	public void both_machines_show_the_same_code()
	{
		var (desktop, laptop) = Meet();

		Assert.Equal(desktop.Code, laptop.Code);
	}

	// The property everything else rests on. A machine in the middle holds its own key, so it can only produce a
	// code that matches one screen; the two humans see different numbers and stop.
	[Fact]
	public void a_machine_in_the_middle_cannot_make_both_screens_agree()
	{
		var desktop = new PairingCeremony(Id("d"), "Desktop", Print("d"));
		var laptop = new PairingCeremony(Id("l"), "Laptop", Print("l"));
		var impostor_to_desktop = new PairingCeremony(Id("m"), "Laptop", Print("m"));
		var impostor_to_laptop = new PairingCeremony(Id("m"), "Desktop", Print("m"));

		// Each real machine believes it is talking to the other, but the key it actually sees is the impostor's.
		desktop.Introduce(impostor_to_desktop.Offer, Print("m"));
		impostor_to_desktop.Introduce(desktop.Offer, Print("d"));
		laptop.Introduce(impostor_to_laptop.Offer, Print("m"));
		impostor_to_laptop.Introduce(laptop.Offer, Print("l"));

		Assert.NotEqual(desktop.Code, laptop.Code);
	}

	// A machine that lies about who it is still has to prove it holds the key, because the code is derived from
	// the certificate presented rather than from anything said in the offer.
	[Fact]
	public void the_code_follows_the_key_presented_not_the_name_claimed()
	{
		var desktop = new PairingCeremony(Id("d"), "Desktop", Print("d"));
		var honest = new PairingCeremony(Id("l"), "Laptop", Print("l"));
		var liar = new PairingCeremony(Id("l"), "Laptop", Print("m"));

		desktop.Introduce(honest.Offer, Print("l"));
		var against_honest = desktop.Code;

		var other = new PairingCeremony(Id("d"), "Desktop", Print("d"));
		other.Introduce(liar.Offer with { Nonce = honest.Offer.Nonce }, Print("m"));

		Assert.NotEqual(against_honest, other.Code);
	}

	[Fact]
	public void a_second_attempt_shows_a_different_code()
	{
		var first = Meet();
		var second = Meet();

		Assert.NotEqual(first.Desktop.Code, second.Desktop.Code);
	}

	[Fact]
	public void the_code_is_six_digits()
	{
		var (desktop, _) = Meet();

		Assert.Equal(PairingCeremony.CodeDigits, desktop.Code.Length);
		Assert.All(desktop.Code, c => Assert.True(char.IsAsciiDigit(c)));
	}

	[Fact]
	public void a_machine_is_paired_once_both_people_have_accepted()
	{
		var (desktop, laptop) = Meet();

		desktop.Receive(laptop.Confirm(true));
		laptop.Receive(desktop.Confirm(true));

		Assert.Equal(EPairingState.Paired, desktop.State);
		Assert.Equal(Id("l"), desktop.Result!.DeviceId);
		Assert.Equal("Laptop", desktop.Result.DisplayName);
	}

	// The recorded fingerprint must be the observed one. Recording what the peer claimed would undo the whole
	// ceremony, because the machine the humans confirmed is the one holding that key.
	[Fact]
	public void pairing_records_the_key_that_was_actually_presented()
	{
		var (desktop, laptop) = Meet();

		desktop.Receive(laptop.Confirm(true));
		desktop.Confirm(true);

		Assert.Equal(Print("l"), desktop.Result!.Fingerprint);
	}

	[Fact]
	public void nobody_is_paired_when_this_person_declines()
	{
		var (desktop, laptop) = Meet();

		desktop.Receive(laptop.Confirm(true));
		desktop.Confirm(false);

		Assert.Equal(EPairingState.Refused, desktop.State);
		Assert.Null(desktop.Result);
	}

	[Fact]
	public void nobody_is_paired_when_the_other_person_declines()
	{
		var (desktop, laptop) = Meet();

		desktop.Confirm(true);
		desktop.Receive(laptop.Confirm(false));

		Assert.Equal(EPairingState.Refused, desktop.State);
		Assert.Null(desktop.Result);
	}

	// A refusal that arrives after this machine has already accepted must still settle the attempt, or an
	// accepted machine would sit waiting on an answer that has already been given.
	[Fact]
	public void a_refusal_cannot_be_overturned_by_a_later_acceptance()
	{
		var (desktop, laptop) = Meet();

		desktop.Receive(new PairingResponse { Version = Protocol.Version, Accepted = false });
		desktop.Confirm(true);
		desktop.Receive(new PairingResponse { Version = Protocol.Version, Accepted = true });

		Assert.Equal(EPairingState.Refused, desktop.State);
		Assert.Null(desktop.Result);
	}

	[Fact]
	public void nothing_is_paired_while_one_person_has_not_answered()
	{
		var (desktop, laptop) = Meet();

		desktop.Confirm(true);

		Assert.Equal(EPairingState.Confirming, desktop.State);
		Assert.Null(desktop.Result);
	}

	// A code shown before the other machine has introduced itself would be a number this machine invented alone,
	// which is exactly what comparing two screens is meant to rule out.
	[Fact]
	public void no_code_is_shown_before_the_other_machine_has_introduced_itself()
	{
		var desktop = new PairingCeremony(Id("d"), "Desktop", Print("d"));

		Assert.Throws<PairingException>(() => desktop.Code);
	}

	[Fact]
	public void nothing_can_be_confirmed_before_the_other_machine_has_introduced_itself()
	{
		var desktop = new PairingCeremony(Id("d"), "Desktop", Print("d"));

		Assert.Throws<PairingException>(() => desktop.Confirm(true));
		Assert.Throws<PairingException>(() => desktop.Receive(new PairingResponse { Version = Protocol.Version, Accepted = true }));
	}

	// Two machines sharing an identity cannot be told apart, so there is nothing for a code to distinguish. A
	// restored backup is a plausible way to arrive here, so the user is told rather than shown a crash.
	[Fact]
	public void a_machine_cannot_pair_with_itself()
	{
		var desktop = new PairingCeremony(Id("d"), "Desktop", Print("d"));
		var twin = new PairingCeremony(Id("d"), "Desktop", Print("d"));

		desktop.Introduce(twin.Offer, Print("d"));

		Assert.Equal(EPairingState.Refused, desktop.State);
	}

	[Fact]
	public void a_machine_presenting_a_key_this_machine_already_holds_is_refused()
	{
		var desktop = new PairingCeremony(Id("d"), "Desktop", Print("d"));
		var clone = new PairingCeremony(Id("l"), "Laptop", Print("d"));

		desktop.Introduce(clone.Offer, Print("d"));

		Assert.Equal(EPairingState.Refused, desktop.State);
	}

	[Fact]
	public void an_offer_this_build_does_not_understand_is_rejected()
	{
		var desktop = new PairingCeremony(Id("d"), "Desktop", Print("d"));
		var laptop = new PairingCeremony(Id("l"), "Laptop", Print("l"));

		Assert.Throws<PairingException>(() => desktop.Introduce(laptop.Offer with { Version = Protocol.Version + 1 }, Print("l")));
		Assert.Throws<PairingException>(() => desktop.Introduce(laptop.Offer with { Nonce = "short" }, Print("l")));
		Assert.Throws<PairingException>(() => desktop.Introduce(laptop.Offer with { DisplayName = "  " }, Print("l")));
	}

	[Fact]
	public void a_certificate_that_could_not_be_fingerprinted_is_rejected()
	{
		var desktop = new PairingCeremony(Id("d"), "Desktop", Print("d"));
		var laptop = new PairingCeremony(Id("l"), "Laptop", Print("l"));

		Assert.Throws<PairingException>(() => desktop.Introduce(laptop.Offer, "not-a-hash"));
	}

	[Fact]
	public void a_ruling_from_a_build_speaking_another_protocol_is_rejected()
	{
		var (desktop, _) = Meet();

		Assert.Throws<PairingException>(() => desktop.Receive(new PairingResponse { Version = Protocol.Version + 1, Accepted = true }));
	}

	[Fact]
	public void the_same_machine_cannot_introduce_itself_twice()
	{
		var (desktop, laptop) = Meet();

		Assert.Throws<PairingException>(() => desktop.Introduce(laptop.Offer, Print("l")));
	}

	// Two machines that have actually met agree, and that agreement is what a user is asked to check.
	private static (PairingCeremony Desktop, PairingCeremony Laptop) Meet()
	{
		var desktop = new PairingCeremony(Id("d"), "Desktop", Print("d"));
		var laptop = new PairingCeremony(Id("l"), "Laptop", Print("l"));

		desktop.Introduce(laptop.Offer, Print("l"));
		laptop.Introduce(desktop.Offer, Print("d"));
		return (desktop, laptop);
	}

	private static string Id(string label)
	{
		return Hex(label, 32);
	}

	private static string Print(string label)
	{
		return Hex(label, 64);
	}

	// Identifiers and fingerprints are hex, so a readable label is turned into hex of the right length rather
	// than used directly: a label like "l" is not a hex digit and would be rejected before reaching the rule
	// under test.
	private static string Hex(string label, int length)
	{
		var digits = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(label)));
		return digits.PadRight(length, '0')[..length];
	}
}
