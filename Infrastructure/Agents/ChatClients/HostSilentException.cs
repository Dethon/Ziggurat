namespace Infrastructure.Agents.ChatClients;

// A model's host that said nothing for all of a wait, or of every wait it was given. The wait ends as a
// cancellation, which is also how a person's stop arrives: whoever holds the turn's own token tells the two
// apart and says so with this. No IOException, which the pipeline would take for its own to ask again after.
public sealed class HostSilentException(Exception? inner = null)
    : Exception("The model's host went silent before its answer was over. Try again in a moment.", inner);