// Copyright (c) Martin Costello, 2024. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

namespace MartinCostello.DotNetBumper;

public static class FileHelpersTests
{
    public static TheoryData<string[], SearchOption> Patterns()
    {
        var patterns = new string[][]
        {
            ["*.csproj"],
            ["*.sln", "*.csproj", "*.fsproj", "*.vbproj"],
            ["Directory.Build.props", "*.csproj", "*.fsproj", "*.pubxml", "*.vbproj"],
            ["*.bash", "*.cmd", "*.ps1", "*.sh", "*.yaml", "*.yml"],
            ["*Dockerfile"],
            [".vsconfig"],
            ["global.json"],
            ["serverless.yml", "serverless.yaml"],
            ["*.json", "global.json"],
            ["*.does-not-exist"],
        };

        var data = new TheoryData<string[], SearchOption>();

        foreach (var pattern in patterns)
        {
            data.Add(pattern, SearchOption.AllDirectories);
            data.Add(pattern, SearchOption.TopDirectoryOnly);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Patterns))]
    public static async Task FindFiles_Returns_Same_Files_As_Searching_For_Each_Pattern(string[] patterns, SearchOption searchOption)
    {
        // Arrange
        using var directory = new TemporaryDirectory();

        string[] fileNames =
        [
            ".vsconfig",
            "build.ps1",
            "build.sh",
            "Directory.Build.props",
            "Dockerfile",
            "global.json",
            "Project.sln",
            "serverless.yml",
            ".github/workflows/build.yml",
            ".github/workflows/deploy.yaml",
            "src/Directory.Build.props",
            "src/App/App.csproj",
            "src/App/App.Dockerfile",
            "src/App/Dockerfile",
            "src/App/global.json",
            "src/App/Properties/PublishProfiles/Profile.pubxml",
            "src/App/Properties/launchSettings.json",
            "src/Library/Library.fsproj",
            "src/Library/Library.fsproj.user",
            "src/Legacy/Legacy.vbproj",
            "src/Legacy/script.cmd",
            "tests/App.Tests/App.Tests.csproj",
            "tests/App.Tests/serverless.yaml",
            "tests/App.Tests/test.bash",
        ];

        foreach (var fileName in fileNames)
        {
            await CreateFileAsync(directory, fileName);
        }

        var expected = new List<string>();

        foreach (var pattern in patterns)
        {
            expected.AddRange(Directory.GetFiles(directory.Path, pattern, searchOption));
        }

        // Act
        var actual = FileHelpers.FindFiles(directory.Path, patterns, searchOption);

        // Assert
        actual.ShouldBe(expected);
    }

    [Fact]
    public static async Task FindFiles_Does_Not_Search_Git_Directory()
    {
        // Arrange
        using var directory = new TemporaryDirectory();

        await CreateFileAsync(directory, ".git/hooks/pre-commit.sh");
        await CreateFileAsync(directory, ".github/build.sh");
        await CreateFileAsync(directory, "build.sh");
        await CreateFileAsync(directory, "src/.gitignore.sh");

        // Act
        var actual = FileHelpers.FindFiles(directory.Path, ["*.sh"]);

        // Assert
        actual.Select((p) => Path.GetRelativePath(directory.Path, p).Replace('\\', '/'))
              .Order(StringComparer.Ordinal)
              .ShouldBe([".github/build.sh", "build.sh", "src/.gitignore.sh"]);
    }

    [Fact]
    public static async Task FindFiles_Uses_File_System_Case_Sensitivity_For_Git_Directory()
    {
        // Arrange
        using var directory = new TemporaryDirectory();

        await CreateFileAsync(directory, ".Git/hooks/pre-commit.sh");
        await CreateFileAsync(directory, "build.sh");

        // A directory that differs from ".git" only by case is only
        // the Git directory if file names are not case-sensitive.
        string[] expected = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? ["build.sh"]
            : [".Git/hooks/pre-commit.sh", "build.sh"];

        // Act
        var actual = FileHelpers.FindFiles(directory.Path, ["*.sh"]);

        // Assert
        actual.Select((p) => Path.GetRelativePath(directory.Path, p).Replace('\\', '/'))
              .Order(StringComparer.Ordinal)
              .ShouldBe(expected);
    }

    [Fact]
    public static void FindFiles_Returns_Empty_List_If_No_Patterns()
    {
        // Arrange
        using var directory = new TemporaryDirectory();

        // Act
        var actual = FileHelpers.FindFiles(directory.Path, []);

        // Assert
        actual.ShouldBeEmpty();
    }

    private static async Task CreateFileAsync(TemporaryDirectory directory, string relativePath)
    {
        var path = Path.Join(directory.Path, relativePath);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        await File.WriteAllTextAsync(path, string.Empty, TestContext.Current.CancellationToken);
    }
}
