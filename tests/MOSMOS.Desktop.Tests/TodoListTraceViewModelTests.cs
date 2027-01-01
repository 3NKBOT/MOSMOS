using MOSMOS.Desktop.ViewModels;

namespace MOSMOS.Desktop.Tests;

public sealed class TodoListTraceViewModelTests
{
    [Fact]
    public void Update_ComputesProgressCountsAndFraction()
    {
        var todo = new TodoListTraceViewModel();

        todo.Update(
            "Ship the fix",
            "in_progress",
            [
                new ProjectPlanStepViewModel("✓", "Inspect"),
                new ProjectPlanStepViewModel("▶", "Patch"),
                new ProjectPlanStepViewModel("○", "Verify"),
                new ProjectPlanStepViewModel("✓", "Report"),
            ],
            "raw plan");

        Assert.Equal("Ship the fix", todo.Goal);
        Assert.Equal("in_progress", todo.State);
        Assert.Equal("raw plan", todo.Raw);
        Assert.Equal(4, todo.TotalCount);
        Assert.Equal(2, todo.CompletedCount);
        Assert.Equal(0.5, todo.ProgressFraction, 3);
        Assert.Equal("2/4", todo.ProgressLabel);
    }

    [Fact]
    public void Update_EmptyPlan_ReportsZeroProgress()
    {
        var todo = new TodoListTraceViewModel();

        todo.Update("Nothing yet", "in_progress", [], "raw");

        Assert.Equal(0, todo.TotalCount);
        Assert.Equal(0, todo.CompletedCount);
        Assert.Equal(0, todo.ProgressFraction);
        Assert.Empty(todo.ProgressLabel);
    }

    [Fact]
    public void Update_KeepsUserCollapseState()
    {
        var todo = new TodoListTraceViewModel();
        Assert.True(todo.IsExpanded);

        todo.IsExpanded = false;
        todo.Update("Goal", "completed", [new ProjectPlanStepViewModel("✓", "Done")], "raw");

        Assert.False(todo.IsExpanded);
        Assert.Equal(1, todo.ProgressFraction);
        Assert.Equal("1/1", todo.ProgressLabel);
    }

    [Fact]
    public void Steps_ExposeCompletionAndActiveState()
    {
        var completed = new ProjectPlanStepViewModel("✓", "Inspect");
        var active = new ProjectPlanStepViewModel("▶", "Patch");
        var pending = new ProjectPlanStepViewModel("○", "Verify");

        Assert.True(completed.IsCompleted);
        Assert.False(completed.IsActive);
        Assert.True(active.IsActive);
        Assert.False(active.IsCompleted);
        Assert.False(pending.IsActive);
        Assert.False(pending.IsCompleted);
    }
}
