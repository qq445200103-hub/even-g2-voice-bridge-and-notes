using EvenVoiceBridge.Core;

namespace EvenVoiceBridge.Core.Tests;

public sealed class ProtocolFixtureCompatibilityTests
{
    [Fact]
    public void Csharp_validator_agrees_with_all_v1_fixture_outcomes()
    {
        var repository = FindRepositoryRoot();
        var fixtureRoot = Path.Combine(repository, "packages", "protocol", "fixtures", "v1");
        var validFiles = Directory.GetFiles(Path.Combine(fixtureRoot, "valid"), "*.json");
        var invalidFiles = Directory.GetFiles(Path.Combine(fixtureRoot, "invalid"), "*.json");

        Assert.Equal(14, validFiles.Length);
        Assert.Equal(9, invalidFiles.Length);
        foreach (var file in validFiles)
        {
            Assert.Null(ProtocolV1Processor.ValidateSyntax(File.ReadAllText(file)));
        }
        foreach (var file in invalidFiles)
        {
            Assert.NotNull(ProtocolV1Processor.ValidateSyntax(File.ReadAllText(file)));
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "packages", "protocol", "fixtures", "v1")))
                return directory.FullName;
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("Repository protocol fixtures were not found.");
    }
}
