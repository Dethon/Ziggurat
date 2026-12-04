using Domain.DTOs;
using Domain.Judgments;
using Domain.Prompts;
using Domain.Skills;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Domain.Monitor;

internal sealed partial class ConversationGroup
{
    // Never faults: a failing preloader or unreadable history is a turn with no head start. The skills
    // offered are known once the warmup has dialled their servers; until then the agent's last session
    // says what they will be (SkillsOffered), so the judgment overlaps the warmup and keeps only what this
    // session offers. A failed warmup is the turn's failure, not a preload error too.
    private async Task<SkillPreload> PreloadAsync(ChannelMessage message, GroupState state)
    {
        var expected = state.Warmup.IsCompleted
            ? null
            : skillsOffered?.Last(state.DeliveryKey.AgentId, state.TenantId);
        if (expected is null && !await WarmedAsync(state))
        {
            return SkillPreload.NotAsked;
        }

        try
        {
            // Before the thread is read: that read is a whole conversation out of Redis the first model
            // call waits on.
            if (skillPreloader!.IsOff)
            {
                return SkillPreload.NotAsked;
            }

            var skills = expected ?? OfferedBy(state);
            if (skills.Count == 0)
            {
                return SkillPreload.NotAsked;
            }

            var history = await state.Agent.GetHistoryAsync(state.Thread, _turnCt);
            var preload = await skillPreloader.PreloadAsync(Request(message, skills, history, state), _turnCt);

            return expected is null
                ? preload
                : await WarmedAsync(state) ? Within(preload, OfferedBy(state)) : SkillPreload.NotAsked;
        }
        catch (Exception ex) when (!_turnCt.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Skill preload failed for conversation {ConversationId}", message.ConversationId);
            var failed = new SkillPreload(SkillPreloadOutcome.Error, []);
            state.Metrics.Publish(SkillPreloader.ToEvent(Request(message, [], [], state), failed));
            return failed;
        }
    }

    private static async Task<bool> WarmedAsync(GroupState state)
    {
        try
        {
            await state.Warmup;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Read off a warmed session only, and remembered for the agent's next group.
    private IReadOnlyList<PromptSkill> OfferedBy(GroupState state)
    {
        var skills = state.Agent.GetSkills(state.Thread);
        skillsOffered?.Remember(state.DeliveryKey.AgentId, state.TenantId, skills);
        return skills;
    }

    // Cut to what this session offers, carrying this session's own copy of each skill.
    private static SkillPreload Within(SkillPreload preload, IReadOnlyList<PromptSkill> offered)
    {
        var byName = offered.ToDictionary(s => s.Name);
        var kept = preload.Skills.Where(s => byName.ContainsKey(s.Name)).Select(s => byName[s.Name]).ToList();
        return kept.Count == 0 && preload.Skills.Count > 0
            ? SkillPreload.NotAsked
            : preload with { Skills = kept, Reads = [.. preload.Reads.Where(r => byName.ContainsKey(r.Skill))] };
    }

    private static SkillPreloadRequest Request(
        ChannelMessage message, IReadOnlyList<PromptSkill> skills, IReadOnlyList<ChatMessage> history, GroupState state) =>
        new(message.Content, skills, history)
        {
            // Paid as the turn is: by the household the agent was built for.
            Caller = new JudgmentCaller(
                message.ConfigPatch?.Model, message.Sender, message.AgentId, state.DeliveryKey.ConversationId)
            {
                Payer = state.Agent.Payer,
                UserId = message.Principal?.Account?.UserId
            },
            ChannelId = message.ChannelId,
            // A preloaded skill's reads go over the session's mounts, which exist once the warmup ends.
            Reader = async (path, ct) =>
            {
                await state.Warmup.WaitAsync(ct);
                return SkillPreloadReads.ReaderOver(state.Agent.GetFileSystemRegistry(state.Thread)) is { } read
                    ? await read(path, ct)
                    : null;
            }
        };
}