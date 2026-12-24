using System.Threading.Tasks;
using STS2Mobile.Steam;
using Xunit;

namespace STS2Mobile.Tests;

// A damaged cloud copy must never replace a good local save.
public class DamagedCloudFileTests
{
    private const string P = "profile1/saves/progress.save";
    private const string Good = "{\"floors_climbed\":10}";

    private readonly FakeLocalStore _local = new();
    private readonly FakeCloudStore _cloud = new();

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("<html>error</html>")]
    public async Task Sync_and_pull_keep_the_local_save(string damaged)
    {
        _local.Files[P] = Good;
        _cloud.Files[P] = damaged;

        await CloudSyncCoordinator.AutoSyncFileAsync(_local, _cloud, P, null);
        await CloudSyncCoordinator.PullFileAsync(_local, _cloud, P);

        Assert.Equal(Good, _local.Files[P]);
        Assert.Equal(0, _local.Writes);
    }

    [Fact]
    public async Task Fresh_install_still_pulls_a_good_cloud_save()
    {
        _cloud.Files[P] = Good;

        await CloudSyncCoordinator.AutoSyncFileAsync(_local, _cloud, P, null);

        Assert.Equal(Good, _local.Files[P]);
    }
}
