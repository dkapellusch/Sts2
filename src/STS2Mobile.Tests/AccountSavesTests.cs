using System;
using System.IO;
using System.Linq;
using STS2Mobile.Steam;
using Xunit;

namespace STS2Mobile.Tests;

public class AccountSavesTests : IDisposable
{
    private readonly string _data = Directory.CreateTempSubdirectory("account-saves").FullName;
    private readonly string _saves;

    public AccountSavesTests() => _saves = Path.Combine(_data, "default", "1");

    public void Dispose() => Directory.Delete(_data, recursive: true);

    private void SwitchTo(string account) => new AccountSaves(_data, _saves).SwitchTo(account);

    private void Write(string path, string content)
    {
        var file = Path.Combine(_saves, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file));
        File.WriteAllText(file, content);
    }

    private string Read(string path)
    {
        var file = Path.Combine(_saves, path);
        return File.Exists(file) ? File.ReadAllText(file) : null;
    }

    private const string Progress = "profile1/saves/progress.save";

    [Fact]
    public void ExistingSavesBelongToTheAccountThatIsLoggedIn()
    {
        Write(Progress, "anna");
        SwitchTo("anna");
        Assert.Equal("anna", Read(Progress));
        SwitchTo("Anna");
        Assert.Equal("anna", Read(Progress));
        Assert.False(Directory.Exists(Path.Combine(_data, "account_saves")));
    }

    [Fact]
    public void EachAccountGetsItsOwnSavesBack()
    {
        Write(Progress, "anna");
        Write("profile.save", "anna");
        Write("modded/profile1/saves/progress.save", "anna modded");
        Write("settings.save", "loud");
        SwitchTo("anna");

        SwitchTo("ben");
        Assert.Equal(new[] { "settings.save" }, Files());
        Assert.Equal("loud", Read("settings.save"));

        Write(Progress, "ben");
        Write("settings.save", "quiet");
        SwitchTo("anna");
        Assert.Equal("anna", Read(Progress));
        Assert.Equal("anna", Read("profile.save"));
        Assert.Equal("anna modded", Read("modded/profile1/saves/progress.save"));
        Assert.Equal("quiet", Read("settings.save"));

        SwitchTo("ben");
        Assert.Equal("ben", Read(Progress));
        Assert.Null(Read("profile.save"));
    }

    [Fact]
    public void UnsentChangesStayWithTheirAccount()
    {
        var unsent = Path.Combine(_data, "cloud_unsent.json");
        Write(Progress, "anna");
        File.WriteAllText(unsent, "anna's");
        SwitchTo("anna");
        SwitchTo("ben");
        Assert.False(File.Exists(unsent));

        File.WriteAllText(unsent, "ben's");
        Write(Progress, "ben");
        SwitchTo("anna");
        Assert.Equal("anna's", File.ReadAllText(unsent));
        Assert.Null(Read("cloud_unsent.json"));
    }

    // Killed after the old saves were stored, before the new owner was noted.
    [Theory]
    [InlineData("anna", "anna")]
    [InlineData("ben", null)]
    public void AnInterruptedSwitchIsFinishedByTheNextLogin(string next, string expected)
    {
        Write(Progress, "anna");
        SwitchTo("anna");
        Directory.CreateDirectory(Path.Combine(_data, "account_saves"));
        Directory.Move(_saves, Path.Combine(_data, "account_saves", "anna"));
        Write("settings.save", "new");
        Directory.CreateDirectory(Path.Combine(_saves, "profile1", "saves"));

        SwitchTo(next);
        Assert.Equal(expected, Read(Progress));
        Assert.Equal("new", Read("settings.save"));
        SwitchTo("anna");
        Assert.Equal("anna", Read(Progress));
    }

    [Fact]
    public void StoredSavesAreNeverReplaced()
    {
        Write(Progress, "new");
        SwitchTo("anna");
        var stored = Path.Combine(_data, "account_saves");
        Directory.CreateDirectory(Path.Combine(stored, "anna"));
        File.WriteAllText(Path.Combine(stored, "anna", "profile.save"), "old");

        SwitchTo("ben");
        var kept = Directory
            .GetFiles(stored, "*", SearchOption.AllDirectories)
            .Select(File.ReadAllText)
            .Order();
        Assert.Equal(new[] { "new", "old" }, kept);
    }

    // Such as when the storage is full: nothing may have moved by then.
    [Fact]
    public void ASwitchThatCannotStartLeavesTheSavesInPlace()
    {
        Write(Progress, "anna");
        SwitchTo("anna");
        Directory.CreateDirectory(Path.Combine(_data, "account_saves"));
        File.WriteAllText(Path.Combine(_data, "account_saves", "ben"), "in the way");

        Assert.ThrowsAny<Exception>(() => SwitchTo("ben"));
        Assert.Equal("anna", Read(Progress));
        SwitchTo("anna");
        Assert.Equal("anna", Read(Progress));
    }

    [Fact]
    public void WorksWithoutAnySaves()
    {
        SwitchTo("anna");
        SwitchTo("ben");
        Assert.False(Directory.Exists(_saves));
    }

    private string[] Files() =>
        Directory
            .GetFiles(_saves, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(_saves, f))
            .ToArray();
}
