using PiAgent.Orchestration;
using PiAgent.Orchestration.State;
using Xunit;

namespace PiAgent.Events.Tests;

public sealed class ToSpecCommandTests
{
    [Fact]
    public void ToSpec_command_routes_to_the_to_spec_task_and_the_tech_lead_profile()
    {
        Assert.Equal(TaskTypes.ToSpec, CommandRegistry.TaskTypeFor("/to-spec"));
        Assert.Equal("tech-lead", CommandRegistry.ProfileFor(TaskTypes.ToSpec));
        Assert.Null(TaskTypes.Next(TaskTypes.ToSpec)); // standalone: nothing chains automatically
    }
}
