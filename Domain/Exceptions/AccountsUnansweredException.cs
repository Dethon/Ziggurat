namespace Domain.Exceptions;

// Something was asked of the accounts service and not answered: it refused to say
// (HouseholdConfigRefusedException), or it could not be asked just now (AccountsUnavailableException). What is
// done without the answer is each reader's own; it catches this, or one of the two where they differ to it, and
// never learns how a call over the network fails. The caller's own cancellation is neither, and stays an
// OperationCanceledException.
public abstract class AccountsUnansweredException(string message, Exception? cause = null) : Exception(message, cause);

// The accounts service could not be asked just now: nothing listens there, it took too long, it answered that it
// cannot answer, or with something that does not read. The cause says which, for a log.
public sealed class AccountsUnavailableException(string message, Exception cause) : AccountsUnansweredException(message, cause);