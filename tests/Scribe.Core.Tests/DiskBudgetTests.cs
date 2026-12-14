namespace Scribe.Core.Tests;

public class DiskBudgetTests
{
    [Fact]
    public void Budget_uses_the_track_rate_and_warns_once_per_level()
    {
        var budget = new DiskBudget();
        const int mono = 48_000 * 2;
        long free = DiskBudget.Reserve + mono * 1200L;
        Assert.Null(budget.Check(-1, mono));
        Assert.Null(budget.Check(free, mono));
        Assert.Equal(10, budget.Check(free, mono * 2));
        Assert.Null(budget.Check(free, mono * 2));
        Assert.Equal(2, budget.Check(DiskBudget.Reserve + mono * 120L, mono));
        Assert.Null(budget.Check(0, mono));
        Assert.Equal(0, new DiskBudget().Check(0, mono));
    }
}
