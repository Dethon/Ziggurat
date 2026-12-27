using Domain.Conversations;
using Domain.Exceptions;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Conversations;

public class TurnEndingTests
{
    private static readonly IReadOnlyList<ChatMessage> _reply = [new(ChatRole.Assistant, "Once upon a time")];

    [Fact]
    public void ARunThatAnswered_IsAnswered() =>
        TurnEnding.Of(_reply, null, stopped: false).ShouldBeOfType<TurnEnding.Answered>().Reply.ShouldBe(_reply);

    // A stop that lands as the last word arrives finds a reply that ended: the run's token is cancelled but
    // nothing threw. Once in a loaded run such a turn was kept nowhere, its write refused by the cancelled token.
    [Fact]
    public void AStopAsTheReplyEnds_IsAStopWithAWholeReply() =>
        TurnEnding.Of(_reply, null, stopped: true).ShouldBeOfType<TurnEnding.Stopped>().Whole.ShouldBe(_reply);

    // The stop tears the stream down under the reader, and the client may say so as a broken connection rather
    // than a cancellation: whether the turn was stopped says which it was.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhateverTheStopTore_IsAStop(bool asACancellation) =>
        TurnEnding.Of(
                null, asACancellation ? new OperationCanceledException() : new IOException("The response ended prematurely."), stopped: true)
            .ShouldBeOfType<TurnEnding.Stopped>().Whole.ShouldBeNull();

    // A wait that ran out is a cancellation nobody asked for: kept as the person's stop, it hid the failure.
    [Fact]
    public void ACancellationOfATurnNobodyStopped_IsAFailure() =>
        TurnEnding.Of(null, new TaskCanceledException("the wait ran out"), stopped: false)
            .ShouldBeOfType<TurnEnding.Failed>().Told.ShouldBe("An error occurred: the wait ran out");

    // In the words the reply showed it in: a refusal's own, and any other error named as one.
    [Theory]
    [InlineData(true, "Your household is out of credit.")]
    [InlineData(false, "An error occurred: the provider fell over")]
    public void AFailure_IsWhatThePersonWasTold(bool refused, string told) =>
        TurnEnding.Of(
                null,
                refused ? new TurnRefusedException("Your household is out of credit.") : new InvalidOperationException("the provider fell over"),
                stopped: false)
            .ShouldBeOfType<TurnEnding.Failed>().Told.ShouldBe(told);
}