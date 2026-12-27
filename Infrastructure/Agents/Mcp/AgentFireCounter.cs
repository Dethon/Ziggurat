using Domain.Contracts;

namespace Infrastructure.Agents.Mcp;

// How many objects a channel server keeps that fire at one of a household's agents, whoever they act for:
// one no person's write delegated fires all the same. A one-shot that has fired does not.
//
// A deployment's server lists every household's and says whose each is; a household's own is that
// household's whatever it says. Null, never none, where the server could not be asked, or listed
// something without saying whose it is or, of this household's, which agent it fires at.
public sealed class AgentFireCounter(IConnectionSet<IChannelConnection> channels)
{
    public async Task<int?> CountAsync(string household, string channelId, string agentId, CancellationToken ct)
    {
        if (channels.Find(channelId, household) is not { } channel || channel is not IKeepsDelegations keeper
                                                                   || await keeper.KeptAsync(ct) is not { } kept)
        {
            return null;
        }

        var own = HouseholdChannels.HouseholdOf(channel).HouseholdId;
        var theirs = kept.Where(k => !k.Spent).Select(k => (Household: own ?? k.Household, k.AgentId))
            .Where(k => k.Household is null || k.Household == household)
            .ToList();
        return theirs.Any(k => k.Household is null || k.AgentId is null) ? null : theirs.Count(k => k.AgentId == agentId);
    }
}