using PiAgent.Orchestration;
using PiAgent.Orchestration.State;
using Xunit;

namespace PiAgent.Events.Tests;

public sealed class TriageCommandTests
{
    [Fact]
    public void Triage_command_routes_to_the_triage_task_and_profile()
    {
        Assert.Equal(TaskTypes.Triage, CommandRegistry.TaskTypeFor("/triage"));
        Assert.Equal("triage", CommandRegistry.ProfileFor(TaskTypes.Triage));
        Assert.Null(TaskTypes.Next(TaskTypes.Triage));
    }
}
