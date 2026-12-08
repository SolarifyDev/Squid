namespace Squid.Message.Models.Plans;

/// <summary>
/// A secret a plan waits for: the slot a person enters it in (<see cref="SlotId"/>, on the page at <see cref="Url"/>), its label, and where it
/// goes in the plan (<see cref="Path"/>, a JSON pointer into the request, <c>/operations/0/body/password</c>). Once it is entered, the plan is
/// previewed again with <c>{"$secret": "&lt;slotId&gt;"}</c> at that path.
/// </summary>
public class PlanSecretNeededDto
{
    public string SlotId { get; set; }

    public string Label { get; set; }

    public string Path { get; set; }

    public string Url { get; set; }
}
