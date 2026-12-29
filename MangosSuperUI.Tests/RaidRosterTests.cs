using MangosSuperUI.Services;
using Xunit;

namespace MangosSuperUI.Tests;

public class RaidRosterTests
{
    [Fact]
    public void NobodyIsDrivenBeforeTheRosterWasRead() => Assert.False(BotBrainService.MayDrive(800, null));

    [Fact]
    public void RaidMembersAreLeftAlone() => Assert.False(BotBrainService.MayDrive(115, new HashSet<int> { 115, 116 }));

    [Fact]
    public void EverybodyElseIsDriven() => Assert.True(BotBrainService.MayDrive(800, new HashSet<int> { 115, 116 }));
}
