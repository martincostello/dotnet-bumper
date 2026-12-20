// Copyright (c) Martin Costello, 2024. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using System.IO.Enumeration;

namespace MartinCostello.DotNetBumper;

internal static class FileHelpers
{
    public const string GitDirectory = ".git";

    private static readonly bool IgnoreFileNameCase = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    private static readonly Encoding UTF8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static string? FindDirectoryInProject(string path, string relativePath)
    {
        var directory = new DirectoryInfo(path);

        do
        {
            var directoryName = Path.Combine(directory.FullName, relativePath);

            if (Directory.Exists(directoryName))
            {
                return directoryName;
            }

            directory = directory.Parent;
        }
        while (directory is not null);

        return null;
    }

    public static string? FindFileInProject(string path, string relativePath)
    {
        var directory = new DirectoryInfo(path);

        do
        {
            var fileName = Path.Combine(directory.FullName, relativePath);

            if (File.Exists(fileName))
            {
                return fileName;
            }

            directory = directory.Parent;
        }
        while (directory is not null);

        return null;
    }

    /// <summary>
    /// Finds the files in the specified directory that match any of the specified search patterns.
    /// </summary>
    /// <param name="path">The path of the directory to search.</param>
    /// <param name="patterns">The search patterns to match against the names of the files.</param>
    /// <param name="searchOption">Whether to search only the directory or all of its subdirectories.</param>
    /// <returns>
    /// The paths of the files found, grouped in the same order as <paramref name="patterns"/>.
    /// </returns>
    /// <remarks>
    /// The results are equivalent to concatenating the result of calling
    /// <see cref="Directory.GetFiles(string, string, SearchOption)"/> for each pattern,
    /// except that the file system is only enumerated once, rather than once for each
    /// pattern, and that the contents of any Git directories are not searched.
    /// </remarks>
    public static List<string> FindFiles(
        string path,
        IReadOnlyList<string> patterns,
        SearchOption searchOption = SearchOption.AllDirectories)
    {
        if (patterns.Count is 0)
        {
            return [];
        }

        // Match the behaviour of Directory.GetFiles(). See
        // https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/IO/Enumeration/FileSystemEnumerableFactory.cs
        var expressions = new string[patterns.Count];

        for (int i = 0; i < expressions.Length; i++)
        {
            expressions[i] = FileSystemName.TranslateWin32Expression(patterns[i]);
        }

        var options = new EnumerationOptions()
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            RecurseSubdirectories = searchOption is SearchOption.AllDirectories,
        };

        var files = new FileSystemEnumerable<string>(path, static (ref entry) => entry.ToSpecifiedFullPath(), options)
        {
            ShouldIncludePredicate = (ref entry) =>
            {
                if (entry.IsDirectory)
                {
                    return false;
                }

                foreach (var expression in expressions)
                {
                    if (FileSystemName.MatchesWin32Expression(expression, entry.FileName, IgnoreFileNameCase))
                    {
                        return true;
                    }
                }

                return false;
            },
            ShouldRecursePredicate = static (ref entry) => !IsGitDirectory(entry.FileName),
        };

        List<string> matches = [.. files];

        if (expressions.Length is 1 || matches.Count is 0)
        {
            return matches;
        }

        // Group the files by the pattern(s) they match to preserve the
        // same ordering as if each pattern had been searched for in turn.
        var result = new List<string>(matches.Count);

        foreach (var expression in expressions)
        {
            foreach (var match in matches)
            {
                if (FileSystemName.MatchesWin32Expression(expression, Path.GetFileName(match.AsSpan()), IgnoreFileNameCase))
                {
                    result.Add(match);
                }
            }
        }

        return result;
    }

    public static bool IsGitDirectory(ReadOnlySpan<char> name)
        => name is GitDirectory;

    public static FileMetadata GetMetadata(string path)
    {
        using (OpenRead(path, out var metadata))
        {
            return metadata;
        }
    }

    public static Stream OpenRead(string path, out FileMetadata metadata)
    {
        var stream = File.OpenRead(path);

        try
        {
            metadata = ReadMetadata(stream);
            return stream;
        }
        catch (Exception)
        {
            stream.Dispose();
            throw;
        }
    }

    public static Stream OpenWrite(string path, out FileMetadata metadata)
    {
        using (OpenRead(path, out metadata))
        {
        }

        return File.OpenWrite(path);
    }

    private static FileMetadata ReadMetadata(Stream stream)
    {
        Debug.Assert(stream.CanSeek, "The stream must be seekable.");
        Debug.Assert(stream.Position == 0, "The stream must be at the start.");

        // See https://stackoverflow.com/a/27976558/1064169
        using var reader = new StreamReader(stream, UTF8NoBom, leaveOpen: true);
        reader.Read();

        var encoding = reader.CurrentEncoding;

        stream.Seek(0, SeekOrigin.Begin);

        var newLine = GetNewLine(reader);

        stream.Seek(0, SeekOrigin.Begin);

        return new(encoding, newLine);
    }

    private static string GetNewLine(StreamReader reader)
    {
        bool hasCarriageReturn = false;

        while (reader.Peek() is not -1)
        {
            var ch = reader.Read();

            if (ch == '\n')
            {
                return hasCarriageReturn ? "\r\n" : "\n";
            }
            else if (hasCarriageReturn)
            {
                return "\r";
            }

            hasCarriageReturn = ch == '\r';
        }

        // Assume the current OS default
        return hasCarriageReturn ? "\r" : Environment.NewLine;
    }
}
