using NetSwitch.Core;
using Xunit;

namespace NetSwitch.UnitTests;

public sealed class FavoritesRegressionTests
{
    private static NetworkProfile Profile(bool favorite) => new(Guid.NewGuid(), "Profile", favorite, Guid.NewGuid(), []);
    [Fact]
    public void Cycling_skips_nonfavorites_and_wraps_only_favorites()
    {
        var first = Profile(true); var excluded = Profile(false); var last = Profile(true);
        Assert.Equal(last, ProfileCycler.Next([first, excluded, last], first.Id));
        Assert.Equal(first, ProfileCycler.Next([first, excluded, last], last.Id));
        Assert.Equal(first, ProfileCycler.Next([first, excluded, last], excluded.Id));
        Assert.Null(ProfileCycler.Next([excluded], excluded.Id));
    }
}
