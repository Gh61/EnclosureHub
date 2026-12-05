using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using EnclosureHub.Core.Printer;
using Microsoft.Extensions.Logging;

namespace EnclosureHub.Printer;

/// <summary>
/// Writes the communication of each print into its own text file ({Directory}/print_{local start}.log) and keeps
/// the last <see cref="PrinterOptions.PrintLogs"/> of them, so a print can be checked afterwards (the in-memory log
/// on the Printer page only holds the last lines). Lines are buffered and flushed every few seconds. Not
/// thread-safe; the connection calls it under its log lock.
/// </summary>
internal sealed partial class PrintLogFiles
{
    private const string Prefix = "print_";
    private const string Extension = ".log";
    private const string FileHeader = "# File: ";
    private const string StartedHeader = "# Started: ";

    private readonly string _directory;
    private readonly ILogger _logger;
    private StreamWriter? _writer;
    private string? _activeName;

    public PrintLogFiles(string directory, ILogger logger)
    {
        _directory = directory;
        _logger = logger;
    }

    public string Directory => _directory;

    /// <summary>A print started: opens a new file with <paramref name="context"/> (the lines before the start) and drops the oldest logs beyond <paramref name="keep"/>.</summary>
    public void Start(string? file, DateTime utc, IEnumerable<PrinterLogEntry> context, int keep)
    {
        Finish(null);
        if (keep <= 0)
            return;

        try
        {
            System.IO.Directory.CreateDirectory(_directory);
            foreach (var old in LogFiles().Skip(keep - 1))
                File.Delete(old.FullName);

            string name = Prefix + utc.ToLocalTime().ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture) + Extension;
            var stream = new FileStream(Path.Combine(_directory, name), FileMode.Create, FileAccess.Write, FileShare.Read);
            _writer = new StreamWriter(stream, new UTF8Encoding(false), 16 * 1024);
            _activeName = name;

            _writer.WriteLine("# EnclosureHub print log (< received from the printer, > sent by the hub, · notes; local time)");
            _writer.WriteLine(FileHeader + (file ?? "?"));
            _writer.WriteLine(StartedHeader + new DateTimeOffset(utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
            _writer.WriteLine("# Lines before the start:");
            foreach (var entry in context)
                Write(entry);
            _writer.WriteLine("# Print started");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Print log in {Dir} cannot be written: {Error}", _directory, ex.Message);
            Close();
        }
    }

    public void Write(PrinterLogEntry entry)
    {
        if (_writer == null)
            return;

        try
        {
            _writer.Write(entry.Utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
            _writer.Write(entry.Direction switch
            {
                PrinterLogDirection.In => " < ",
                PrinterLogDirection.Out => " > ",
                _ => " · ",
            });
            _writer.WriteLine(entry.Text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Print log {Name} cannot be written: {Error}", _activeName, ex.Message);
            Close();
        }
    }

    /// <summary>The print ended: writes the summary and closes the file.</summary>
    public void Finish(string? summary)
    {
        if (_writer == null)
            return;

        try
        {
            if (summary != null)
                _writer.WriteLine("# " + summary);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // closed below anyway
        }

        Close();
    }

    public void Flush()
    {
        try
        {
            _writer?.Flush();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Print log {Name} cannot be written: {Error}", _activeName, ex.Message);
            Close();
        }
    }

    public IReadOnlyList<PrintLogInfo> List()
    {
        Flush();
        try
        {
            return [.. LogFiles().Select(f => Describe(f))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public Stream? Open(string name)
    {
        if (!NameRegex().IsMatch(name))
            return null;

        Flush();
        string path = Path.Combine(_directory, name);
        try
        {
            return File.Exists(path) ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private PrintLogInfo Describe(FileInfo file)
    {
        string? printed = null;
        DateTime? started = null;
        try
        {
            using var reader = new StreamReader(new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            for (int i = 0; i < 4 && reader.ReadLine() is { } line; i++)
            {
                if (line.StartsWith(FileHeader, StringComparison.Ordinal))
                    printed = line[FileHeader.Length..];
                else if (line.StartsWith(StartedHeader, StringComparison.Ordinal)
                         && DateTimeOffset.TryParseExact(line[StartedHeader.Length..], "yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
                    started = value.UtcDateTime;
            }
        }
        catch (IOException)
        {
            // listed without the header details
        }

        return new PrintLogInfo(file.Name, printed, started, file.LastWriteTimeUtc, file.Length, file.Name == _activeName);
    }

    /// <summary>Newest first (the names sort by the start time).</summary>
    private IEnumerable<FileInfo> LogFiles()
        => System.IO.Directory.Exists(_directory)
            ? new DirectoryInfo(_directory).EnumerateFiles(Prefix + "*" + Extension)
                .Where(f => NameRegex().IsMatch(f.Name))
                .OrderByDescending(f => f.Name, StringComparer.Ordinal)
                .ToList()
            : [];

    private void Close()
    {
        try
        {
            _writer?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // nothing more to save
        }

        _writer = null;
        _activeName = null;
    }

    [GeneratedRegex(@"^print_\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}\.log$")]
    private static partial Regex NameRegex();
}
