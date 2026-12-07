using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Ankus.PgConfig;

/// <summary>
/// Finds what PostgreSQL's logging collector wrote during one start, so a failed start can report it beside stderr.
/// </summary>
/// <remarks>
/// Once the collector starts, the postmaster sends everything after <c>redirecting log output to logging collector
/// process</c> to the collector's files, so a later startup error never reaches the file <c>pg_ctl -l</c> names. The
/// collector lists its current files in <c>current_logfiles</c>, which its own process writes after it starts, possibly
/// after the postmaster has already exited. The messages matched here are the ones the C locale writes, which
/// <c>initdb --locale=C</c> sets for Ankus clusters.
/// </remarks>
/// <param name="dataDirectory">The cluster's data directory, which the collector resolves relative paths against.</param>
/// <param name="nativeFile">The file pg_ctl sends the postmaster's stderr to.</param>
/// <param name="nativeLength">That file's length before the start.</param>
/// <param name="lengths">The lengths of the files <c>current_logfiles</c> listed before the start.</param>
internal sealed class PostgresCollectorLog(string dataDirectory, string nativeFile, long nativeLength, Dictionary<string, long> lengths)
{
    /// <summary>
    /// The message the postmaster writes to stderr when the collector takes over its output.
    /// </summary>
    internal const string RedirectMessage = "redirecting log output to logging collector process";

    /// <summary>
    /// The postmaster's last message, which it logs as it removes its lock file.
    /// </summary>
    internal const string ShutdownMessage = "database system is shut down";

    /// <summary>
    /// The most of one file that a report includes, which a single start's messages never approach.
    /// </summary>
    internal const int MaximumLength = 64 * 1024;

    /// <summary>
    /// How long collected text must stay unchanged before a read that never sees the last message ends.
    /// </summary>
    private static readonly TimeSpan s_settle = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Records the collector's files and the stderr file before a start.
    /// </summary>
    /// <param name="dataDirectory">The cluster's data directory.</param>
    /// <param name="nativeFile">The file pg_ctl sends the postmaster's stderr to.</param>
    /// <returns>The snapshot.</returns>
    public static PostgresCollectorLog Capture(string dataDirectory, string nativeFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeFile);
        var lengths = new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            foreach ((string _, string file) in ReadCurrentFiles(dataDirectory))
            {
                lengths[file] = Length(file);
            }

            return new(dataDirectory, nativeFile, Length(nativeFile), lengths);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The snapshot only narrows a failed start's report, so a file it cannot read never stops the start.
            return new(dataDirectory, nativeFile, 0, new(StringComparer.Ordinal));
        }
    }

    /// <summary>
    /// Reads what the collector wrote after the snapshot. When this start's stderr shows that the collector took over,
    /// waits for the collector to write the postmaster's last message, for its text to settle, or for the timeout.
    /// </summary>
    /// <param name="timeout">The longest wait for the collector.</param>
    /// <param name="cancellationToken">Cancels waiting.</param>
    /// <returns>A line naming the file and the text the collector added to it, or empty text when it added none.</returns>
    public async Task<string> ReadAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool redirected = ReadFrom(nativeFile, nativeLength).Contains(RedirectMessage, StringComparison.Ordinal);
        long started = Stopwatch.GetTimestamp();
        long changed = started;
        (string? file, string text) = ReadAdded();
        while (redirected && !text.Contains(ShutdownMessage, StringComparison.Ordinal) &&
            Stopwatch.GetElapsedTime(started) < timeout &&
            (text.Length == 0 || Stopwatch.GetElapsedTime(changed) < s_settle))
        {
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            (string? latestFile, string latest) = ReadAdded();
            if (latestFile != file || latest != text)
            {
                (file, text) = (latestFile, latest);
                changed = Stopwatch.GetTimestamp();
            }
        }

        return file is null || text.Length == 0 ? string.Empty : $"PostgreSQL's logging collector wrote to {file}:\n{text}";
    }

    /// <summary>
    /// Reads the text added to the collector's current file, choosing its stderr file over csvlog and jsonlog.
    /// </summary>
    /// <returns>The file and its added text, or no file when <c>current_logfiles</c> lists none.</returns>
    private (string? File, string Text) ReadAdded()
    {
        string? file = null;
        foreach ((string destination, string path) in ReadCurrentFiles(dataDirectory))
        {
            if (file is null || destination == "stderr")
            {
                file = path;
            }

            if (destination == "stderr")
            {
                break;
            }
        }

        if (file is null)
        {
            return (null, string.Empty);
        }

        long offset = lengths.GetValueOrDefault(file);
        long length = Length(file);
        if (offset > length)
        {
            // log_truncate_on_rotation emptied the file and the collector started over.
            offset = 0;
        }

        if (length - offset > MaximumLength)
        {
            // A file the snapshot never saw can hold days of a server's earlier output; keep its whole last lines.
            string tail = ReadFrom(file, length - MaximumLength);
            int line = tail.IndexOf('\n', StringComparison.Ordinal);
            return (file, line < 0 ? tail : tail[(line + 1)..]);
        }

        return (file, ReadFrom(file, offset));
    }

    /// <summary>
    /// Reads the destinations and full paths <c>current_logfiles</c> lists, one <c>destination path</c> per line.
    /// </summary>
    /// <param name="dataDirectory">The data directory, the collector's working directory.</param>
    /// <returns>The listed files, or none when the file is absent.</returns>
    private static List<(string Destination, string Path)> ReadCurrentFiles(string dataDirectory)
    {
        var files = new List<(string Destination, string Path)>();
        foreach (string entry in ReadFrom(Path.Join(dataDirectory, "current_logfiles"), 0).Split('\n'))
        {
            string line = entry.TrimEnd('\r');
            int space = line.IndexOf(' ', StringComparison.Ordinal);
            if (space > 0 && space < line.Length - 1)
            {
                files.Add((line[..space], Path.GetFullPath(line[(space + 1)..], dataDirectory)));
            }
        }

        return files;
    }

    /// <summary>
    /// Measures a file the server may hold open, through a handle, which Windows keeps current while the file grows.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>Its length, or zero when it is absent.</returns>
    private static long Length(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return stream.Length;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Reads a file the server may hold open, from an offset to its end.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="offset">The byte offset to start at.</param>
    /// <returns>The text, or empty text when the file is absent.</returns>
    private static string ReadFrom(string path, long offset)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Position = offset <= stream.Length ? offset : 0;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return string.Empty;
        }
    }
}
