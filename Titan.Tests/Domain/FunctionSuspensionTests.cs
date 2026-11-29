using Titan.Domain.Aggregates.Function;

namespace Titan.Tests.Domain;

// A function's suspension follows its tenant's (titan-ops features/ovc-function/design.md#function-lifecycle): what is
// wanted, what was last sent to the cluster, and at most one suspend or resume waiting. One is asked only while no
// deploy or delete waits, so the cluster never sees a suspension and a deploy or delete of the function at once in an
// order the control plane did not choose; the end of that operation asks the one held back.
public class FunctionSuspensionTests
{
    private static Function ARunningFunction()
    {
        Function function = TestFunctions.AFunction();
        function.Running();
        return function;
    }

    [Fact]
    public void Suspend_OfAFunctionOnTheCluster_AsksASuspend()
    {
        Function function = ARunningFunction();

        Guid? requestId = function.Suspend();

        Assert.NotNull(requestId);
        Assert.True(function.Suspended);
        Assert.True(function.SuspensionSent);
        Assert.Equal(requestId, function.SuspensionOperation.PendingId);
        Assert.Equal(FunctionStatus.Active, function.Status);
    }

    [Fact]
    public void Resume_AfterTheSuspendEnded_AsksAResume()
    {
        Function function = ARunningFunction();
        Guid suspend = function.Suspend()!.Value;
        Assert.True(function.SuspensionSucceeded(suspend));

        Guid? resume = function.Resume();

        Assert.NotNull(resume);
        Assert.False(function.Suspended);
        Assert.False(function.SuspensionSent);
        Assert.Equal(resume, function.SuspensionOperation.PendingId);
    }

    [Fact]
    public void Suspend_AsARepeat_AsksNothing()
    {
        Function function = ARunningFunction();
        function.SuspensionSucceeded(function.Suspend()!.Value);

        Assert.Null(function.Suspend());
        Assert.Null(function.SuspensionOperation.PendingId);
    }

    // The cluster runs the suspension and the deploy in the order they reach it: the deploy could make the CronJob after
    // the suspend, unsuspended. Held back, the suspend goes once the deploy ended.
    [Fact]
    public void Suspend_WhileADeployWaits_IsHeldBack_AndAskedWhenTheDeployEnds()
    {
        foreach (bool deploySucceeds in new[] { true, false })
        {
            Function function = ARunningFunction();
            Guid deploy = function.Deploy(function.WithVersion().Id);

            Assert.Null(function.Suspend());
            Assert.True(function.Suspended);
            Assert.False(function.SuspensionSent);

            if (deploySucceeds)
            {
                function.DeploySucceeded(deploy, TestFunctions.ServiceOf(function));
            }
            else
            {
                function.DeployFailed(deploy, null, "r", "d");
            }
            Guid? asked = function.AskSuspension();
            Assert.NotNull(asked);
            Assert.True(function.SuspensionSent);
        }
    }

    [Fact]
    public void Suspend_WhileADeleteWaits_IsHeldBack_AndNeverAskedOnceTheFunctionIsDeleted()
    {
        Function function = ARunningFunction();
        Guid delete = function.Delete()!.OperationId;

        Assert.Null(function.Suspend());
        function.DeleteSucceeded(delete);

        Assert.Null(function.AskSuspension());
        Assert.Null(function.SuspensionOperation.PendingId);
    }

    // One suspension command at a time: a resume asked while the suspend waits goes after it, so the two never cross on
    // the cluster.
    [Fact]
    public void Resume_WhileTheSuspendWaits_IsHeldBack_AndAskedWhenTheSuspendEnds()
    {
        Function function = ARunningFunction();
        Guid suspend = function.Suspend()!.Value;

        Assert.Null(function.Resume());
        Assert.False(function.Suspended);
        Assert.True(function.SuspensionSent);

        Assert.True(function.SuspensionSucceeded(suspend));
        Guid? resume = function.AskSuspension();

        Assert.NotNull(resume);
        Assert.False(function.SuspensionSent);
    }

    [Fact]
    public void SuspendThenResume_BeforeTheSuspendEnds_LeavesNothingToAskOnceTheResumeIsBackWhereItStarted()
    {
        Function function = ARunningFunction();
        Guid suspend = function.Suspend()!.Value;
        function.Resume();
        function.Suspend();

        function.SuspensionSucceeded(suspend);

        Assert.Null(function.AskSuspension());
    }

    // Never on the cluster: nothing to take off it, and nothing will be put there while the tenant is suspended.
    [Fact]
    public void Suspend_OfAFunctionTheClusterNeverHeardOf_AsksNothing_AndResumeAsksNothingEither()
    {
        Function function = TestFunctions.AFunction();
        function.WithVersion();

        Assert.Null(function.Suspend());
        Assert.True(function.Suspended);
        Assert.Null(function.Resume());
        Assert.Null(function.SuspensionOperation.PendingId);
    }

    [Fact]
    public void Suspend_OfADeletedFunction_AsksNothing()
    {
        Function function = TestFunctions.AFunction();
        function.Delete();

        Assert.Null(function.Suspend());
    }

    [Fact]
    public void SuspensionFailed_RecordsTheReason_AndWaitsOnNothing()
    {
        Function function = ARunningFunction();
        Guid suspend = function.Suspend()!.Value;

        Assert.True(function.SuspensionFailed(suspend, "The function could not be taken off the public gateway.", "detail"));

        Assert.Null(function.SuspensionOperation.PendingId);
        Assert.Equal("The function could not be taken off the public gateway.", function.SuspensionOperation.FailureReason);
        Assert.True(function.Suspended);
        Assert.Null(function.AskSuspension());
    }

    [Fact]
    public void SuspensionMoves_OfAnotherRequest_ReturnFalse()
    {
        Function function = ARunningFunction();
        Guid suspend = function.Suspend()!.Value;

        Assert.False(function.SuspensionSucceeded(Guid.NewGuid()));
        Assert.False(function.SuspensionFailed(Guid.NewGuid(), "r", "d"));
        Assert.Equal(suspend, function.SuspensionOperation.PendingId);
        Assert.False(function.WaitsOnSuspension(Guid.NewGuid()));
        Assert.True(function.WaitsOnSuspension(suspend));
    }

    // The reconciler's desired state: only at rest, so a CronJob or a visibility an operation is changing is not drift.
    [Fact]
    public void DesiredOnTheCluster_IsTheRunningVersionsScheduleAndTheSuspension_OnlyWhileNothingWaits()
    {
        Function function = TestFunctions.AFunction();
        FunctionVersion version = function.AddVersion(TestFunctions.Spec(function, schedule: "*/5 * * * *"));
        Assert.Null(function.DesiredOnTheCluster());

        function.Running(version);
        Assert.Equal(new FunctionDesired(version.Id, "*/5 * * * *", false), function.DesiredOnTheCluster());

        Guid suspend = function.Suspend()!.Value;
        Assert.Null(function.DesiredOnTheCluster());
        function.SuspensionSucceeded(suspend);
        Assert.Equal(new FunctionDesired(version.Id, "*/5 * * * *", true), function.DesiredOnTheCluster());

        function.Resume();
        Guid deploy = function.Deploy(function.WithVersion().Id);
        Assert.Null(function.DesiredOnTheCluster());
        function.DeploySucceeded(deploy, TestFunctions.ServiceOf(function));
        Assert.Null(function.DesiredOnTheCluster()); // the resume still waits
    }
}
