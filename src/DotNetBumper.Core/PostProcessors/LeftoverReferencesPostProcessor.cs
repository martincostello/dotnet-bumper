// Copyright (c) Martin Costello, 2024. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using MartinCostello.DotNetBumper.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Spectre.Console;
using GitIgnore = Ignore.Ignore;

namespace MartinCostello.DotNetBumper.PostProcessors;

internal sealed partial class LeftoverReferencesPostProcessor(
    IAnsiConsole console,
    IEnvironment environment,
    BumperConfigurationProvider configurationProvider,
    BumperLogContext logContext,
    IOptions<UpgradeOptions> options,
    ILogger<LeftoverReferencesPostProcessor> logger) : PostProcessor(console, environment, options, logger)
{
    private static readonly char[] DirectorySeparators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    static LeftoverReferencesPostProcessor()
    {
        MimeTypes.FallbackMimeType = string.Empty;
    }

    protected override string Action => "Find leftover references";

    protected override string InitialStatus => "Search files";

    internal static async Task<List<PotentialFileEdit>> FindReferencesAsync(
        ProjectFile file,
        Version channel,
        CancellationToken cancellationToken)
    {
        int lineNumber = 0;
        var result = new List<PotentialFileEdit>();
        var expectedTfm = channel.ToTargetFramework();
        var findRuntimeIds = channel >= DotNetVersions.EightPointZero;

        // Read the file a line at a time, rather than all at once, so that the entire
        // content of large files does not need to be held in memory. The reader does its
        // own buffering, so the buffer of the stream is disabled to avoid copying twice.
        var options = new FileStreamOptions()
        {
            BufferSize = 0,
            Options = FileOptions.SequentialScan,
        };

        using var reader = new StreamReader(file.FullPath, options);

        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            FindReferences(line, ++lineNumber, channel, expectedTfm, findRuntimeIds, result);
        }

        if (result.Count > 1)
        {
            result.Sort(static (x, y) =>
            {
                int comparison = x.Line.CompareTo(y.Line);
                return comparison is 0 ? x.Column.CompareTo(y.Column) : comparison;
            });
        }

        return result;

        static void FindReferences(
            string line,
            int lineNumber,
            Version channel,
            string expectedTfm,
            bool findRuntimeIds,
            List<PotentialFileEdit> result)
        {
            if (findRuntimeIds && line.Contains('-', StringComparison.Ordinal))
            {
                foreach (var match in RuntimeIdentifier.EnumerateMatches(line))
                {
                    var value = line.AsSpan(match.Index, match.Length);

                    if (RuntimeIdentifier.IsNonPortable(value))
                    {
                        result.Add(new(lineNumber, match.Index + 1, value.ToString()));
                    }
                }
            }

            if (line.Contains(expectedTfm, StringComparison.Ordinal))
            {
                return;
            }

            foreach (var match in line.AsSpan().EnumerateTargetFrameworkMonikers())
            {
                var value = line.AsSpan(match.Index, match.Length);

                if (value.ToVersionFromTargetFramework() is { } version && version < channel)
                {
                    result.Add(new(lineNumber, match.Index + 1, value.ToString()));
                }
            }
        }
    }

    internal async IAsyncEnumerable<ProjectFile> EnumerateProjectFilesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        (var ignoredFiles, var ignoredDirectories) = await LoadGitIgnoreAsync(cancellationToken);

        var options = new EnumerationOptions()
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            RecurseSubdirectories = true,
        };

        var files = new FileSystemEnumerable<ProjectFile>(
            Options.ProjectPath,
            static (ref entry) => new(entry.ToSpecifiedFullPath(), GetRelativePath(ref entry)),
            options)
        {
            ShouldIncludePredicate = (ref entry) =>
            {
                // Check for cancellation here, as well as for each file found, so that the
                // search can still be cancelled if all of the remaining files are excluded.
                cancellationToken.ThrowIfCancellationRequested();

                // Exclude files based on their type first as it is much cheaper than testing the ignore rules
                return !entry.IsDirectory && !IsIgnoredFileType(entry.FileName);
            },
            ShouldRecursePredicate = (ref entry) =>
            {
                // Like Git itself, do not search any directories which are ignored. This avoids enumerating and testing
                // each of the files in directories that often contain many files, such as .git, bin, obj and node_modules.
                // Git directories are never searched, even if there are no ignore rules, as they only contain metadata.
                return !FileHelpers.IsGitDirectory(entry.FileName) &&
                       ignoredDirectories?.IsIgnored(GetRelativePath(ref entry)) is not true;
            },
        };

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (ignoredFiles?.IsIgnored(file.RelativePath) is true)
            {
                continue;
            }

            yield return file;
        }

        static string GetRelativePath(ref FileSystemEntry entry)
        {
            // The entry is always within the root directory, so the path relative to the root
            // can be computed directly without needing to resolve and compare the full paths.
            var directory = entry.Directory[entry.RootDirectory.Length..].TrimStart(DirectorySeparators);
            var separator = directory.IsEmpty ? default : "/";

            return PathHelpers.Normalize(string.Concat(directory, separator, entry.FileName));
        }
    }

    protected override async Task<ProcessingResult> PostProcessCoreAsync(
        UpgradeInfo upgrade,
        StatusContext context,
        CancellationToken cancellationToken)
    {
        var references = new Dictionary<ProjectFile, List<PotentialFileEdit>>();

        await foreach (var file in EnumerateProjectFilesAsync(cancellationToken).WithCancellation(cancellationToken))
        {
            context.Status = StatusMessage($"Searching {file.RelativePath}...");

            var fileReferences = await FindReferencesAsync(file, upgrade.Channel, cancellationToken);

            if (fileReferences.Count > 0)
            {
                references[file] = fileReferences;
            }
        }

        if (references.Count > 0)
        {
            RenderTable(references);
        }

        return ProcessingResult.Success;
    }

    private static bool IsIgnoredFileType(ReadOnlySpan<char> fileName)
    {
        if (!MimeTypes.TryGetMimeType(fileName, out var mimeType))
        {
            return false;
        }

        var type = mimeType.AsSpan();
        int index = type.IndexOf('/');

        if (index < 1)
        {
            return false;
        }

        return type[..index] switch
        {
            "application" or "font" or "image" or "video" => type[(index + 1)..] is not "x-sh", // Include shell scripts
            _ => false,
        };
    }

    private void RenderTable(Dictionary<ProjectFile, List<PotentialFileEdit>> references)
    {
        logContext.RemainingReferences = references;

        var table = new Table
        {
            Title = new TableTitle($"Remaining References - {references.Sum((p) => p.Value.Count)}"),
        };

        table.AddColumn("[bold]Location[/]");
        table.AddColumn("[bold]Match[/]");

        foreach ((var file, var values) in references.OrderBy((p) => p.Key.RelativePath))
        {
            foreach (var item in values.OrderBy((p) => p.Line).ThenBy((p) => p.Column))
            {
                table.AddRow(Location(file, item, TaskEnvironment), Match(item.Text));
            }
        }

        Console.WriteLine();
        Console.Write(table);

        static Markup Location(ProjectFile file, PotentialFileEdit edit, IEnvironment environment)
        {
            string path = $"{file.RelativePath.EscapeMarkup()}:{edit.Line}";

            if (environment.SupportsLinks)
            {
                string location = VisualStudioCodeLink(file, edit);
                path = $"[link={location}]{path}[/]";
            }

            return new Markup(path);
        }

        static Markup Match(string text) => new($"[{Color.Yellow}]{text.EscapeMarkup()}[/]");

        static string VisualStudioCodeLink(ProjectFile file, PotentialFileEdit? edit = null)
        {
            // See https://code.visualstudio.com/docs/editor/command-line#_opening-vs-code-with-urls
            var builder = new StringBuilder("vscode://file/")
                .Append(file.FullPath.Replace('\\', '/').EscapeMarkup());

            if (edit is not null)
            {
                builder.Append(':')
                       .Append(edit.Line)
                       .Append(':')
                       .Append(edit.Column);
            }

            return builder.ToString();
        }
    }

    private async Task<(GitIgnore? Files, GitIgnore? Directories)> LoadGitIgnoreAsync(CancellationToken cancellationToken)
    {
        // Two sets of the same rules are used: one to test files, and one to test directories.
        // A rule with a trailing slash only matches directories, but the path of a directory
        // can only be tested with a trailing slash if rules that match the contents of a directory
        // but not the directory itself (e.g. "packages/*") are not to match it. As only the paths
        // of directories are tested with the second set of rules, any trailing slash is removed.
        var files = new GitIgnore();
        var directories = new GitIgnore();

        var config = await configurationProvider.GetAsync(cancellationToken);

        foreach (var rule in config.RemainingReferencesIgnore)
        {
            AddRule(PathHelpers.Normalize(rule));
        }

        const string GitDirectory = FileHelpers.GitDirectory;
        const string GitIgnoreFile = ".gitignore";

        var gitDirectory = FileHelpers.FindDirectoryInProject(Options.ProjectPath, GitDirectory);

        if (gitDirectory is not null)
        {
            var gitignore = FileHelpers.FindFileInProject(Options.ProjectPath, GitIgnoreFile);

            if (File.Exists(gitignore))
            {
                AddRule(GitDirectory);

                foreach (var rule in await File.ReadAllLinesAsync(gitignore, cancellationToken))
                {
#if NET11_0_OR_GREATER
                    if (!string.IsNullOrWhiteSpace(rule) && !rule.StartsWith('#', StringComparison.Ordinal))
#else
                    if (!string.IsNullOrWhiteSpace(rule) && !rule.StartsWith('#'))
#endif
                    {
                        AddRule(rule);
                    }
                }
            }
        }

        return files.OriginalRules.Count is 0 ? default : (files, directories);

        void AddRule(string rule)
        {
            files.Add(rule);
            directories.Add(rule.Length > 1 && rule[^1] is '/' ? rule[..^1] : rule);
        }
    }
}
