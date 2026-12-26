using Falah.Client.Windowing;
using Xunit;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-26: «لما ابلكيشن يفتح ويجى يدوس عليه ... مش عايزه يتفتح، يقوله فى واحد مفتوح». One copy of each
/// station on a computer: a second start finds the first and does not open.</summary>
public sealed class SingleInstanceTests
{
    private static string Name() => "Falah.Tests.SingleInstance." + Guid.NewGuid().ToString("N");

    [Fact]
    public void The_first_start_opens_and_a_second_start_finds_it()
    {
        var name = Name();
        using var first = SingleInstance.Claim(name);
        using var second = SingleInstance.Claim(name);

        Assert.True(first.IsFirst);
        Assert.False(second.IsFirst);
    }

    [Fact]
    public void Once_the_first_closes_the_program_opens_again()
    {
        var name = Name();
        SingleInstance.Claim(name).Dispose();

        using var again = SingleInstance.Claim(name);
        Assert.True(again.IsFirst);
    }

    [Fact]
    public void The_till_and_the_call_center_do_not_stop_each_other()
    {
        using var till = SingleInstance.Claim(SingleInstance.CashierKey + Guid.NewGuid().ToString("N"));
        using var desk = SingleInstance.Claim(SingleInstance.CallCenterKey + Guid.NewGuid().ToString("N"));

        Assert.True(till.IsFirst && desk.IsFirst);
        Assert.NotEqual(SingleInstance.CashierKey, SingleInstance.CallCenterKey);
    }
}
