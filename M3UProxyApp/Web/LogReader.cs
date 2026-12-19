using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;

namespace DotNetLab.M3UProxyApp.Web;

internal sealed class LogReader(FileLogOptions options, LogRedactor redactor, bool hasPlaylistNamedUnknown)
{
    private const int TailBytesPerFile = 1024 * 1024;
    private const int EventLimit = 20;
    private const string RequestOperations = @"M3U playlist|XMLTV EPG|Xtream [\p{L}\p{Nd}_-]+|movie artwork|(?:movie|series|live|timeshift|media) stream";
    private readonly Regex unassignedRequest = new($"^<-- (?:LOCAL|UPSTREAM) (?:GET|HEAD) (?:{RequestOperations}) source={Regex.Escape(redactor.Redact("unknown"))} {Regex.Escape(redactor.Redact("client_ip"))}=", RegexOptions.CultureInvariant);

    public Task<LogReadResult> ReadGeneralAsync(LogLevel? level, CancellationToken cancellationToken) => ReadEntriesAsync(ParseGeneral, level, cancellationToken);

    public Task<LogReadResult> ReadErrorsAsync(LogLevel? level, CancellationToken cancellationToken)
    {
        var response = CreateResponsePattern(".+?");

        return ReadEntriesAsync(line => line.Category is "DotNetLab.M3UProxyApp.ProxyRequestLogger" ? DescribeRequestError(line.Time, response.Match(line.Message), includePlaylist: true) : null, level, cancellationToken);
    }

    public Task<LogReadResult> ReadAsync(ProxySource source, LogLevel? level, CancellationToken cancellationToken)
    {
        var sourceName = Regex.Escape(redactor.Redact(source.Name));
        var playlistJob = Regex.Escape(redactor.Redact(source.Playlist.Name));
        var epgJob = source.Epg is { } epg ? redactor.Redact(epg.Name) : null;
        var jobs = epgJob is null ? playlistJob : $"{playlistJob}|{Regex.Escape(epgJob)}";
        var download = new Regex($"^(?:Download (?<action>completed|failed|cancelled) job=|Requested download timed out job=)(?<job>{jobs})(?: bytes=(?<bytes>[0-9]+) duration_ms=[0-9]+| exception=(?<exception>[A-Za-z0-9_]+):(?<error>.*))?$", RegexOptions.CultureInvariant);
        var connection = new Regex($"^<-- UPSTREAM GET Xtream login source={sourceName} origin=settings status=(?<status>[0-9]{{3}}) upstream_status=(?:(?<upstream>[0-9]{{3}})|\\(null\\))? ", RegexOptions.CultureInvariant);
        var response = CreateResponsePattern(sourceName);

        return ReadEntriesAsync(line => ParsePlaylist(line, download, connection, response, epgJob), level, cancellationToken);
    }

    public Task<LogReadResult> ReadLocalAsync(string playlist, LogLevel? level, CancellationToken cancellationToken)
    {
        var name = Regex.Escape(redactor.Redact(playlist));
        var response = CreateResponsePattern(name);
        var scan = new Regex($"^(?:Local movie scan completed|Movie folder unavailable|Local movie metadata refresh failed|Could not save local movie catalog) playlist={name}(?: (?:movies|folder|reason)=|$)", RegexOptions.CultureInvariant);

        return ReadEntriesAsync(line => ParseLocalPlaylist(line, response, scan), level, cancellationToken);
    }

    private Regex CreateResponsePattern(string playlistPattern)
    {
        var clientIpField = Regex.Escape(redactor.Redact("client_ip"));
        var userAgentField = Regex.Escape(redactor.Redact("user_agent"));

        return new Regex($$"""
            ^<-- (?<source>LOCAL|UPSTREAM) (?:GET|HEAD) (?<operation>{{RequestOperations}}) source=(?<playlist>{{playlistPattern}}) {{clientIpField}}=\S+ {{userAgentField}}="(?:\\.|[^"\\])*"(?: file_source=(?<cache>CACHE|SERVER_REFRESH) file_age=\S+)? status=(?<status>[0-9]{3}) outcome=(?<outcome>completed|aborted|failed) duration_ms=[0-9]+(?: error_reason=(?<reason>[a-z_]+))?$
            """, RegexOptions.CultureInvariant);
    }

    private async Task<LogReadResult> ReadEntriesAsync(Func<LogLine, LogEntry?> parse, LogLevel? level, CancellationToken cancellationToken)
    {
        if (options.Enabled is false)
        {
            return new LogReadResult([], "File logging is disabled. Enable it under Logging to see recent activity.");
        }

        var path = Path.GetFullPath(options.Path, AppContext.BaseDirectory);
        var selectedLevel = level?.ToString();
        var entries = new List<LogEntry>();

        foreach (var file in LogPaths(path))
        {
            try
            {
                await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
                var offset = Math.Max(0, stream.Length - TailBytesPerFile);
                stream.Position = offset;
                using var reader = new StreamReader(stream);

                if (offset > 0)
                {
                    await reader.ReadLineAsync(cancellationToken);
                }

                while (await reader.ReadLineAsync(cancellationToken) is { } line)
                {
                    if (ReadLine(line) is { } logLine && (selectedLevel is null || logLine.Level == selectedLevel) && parse(logLine) is { } entry)
                    {
                        entries.Add(entry);
                    }
                }
            }
            catch (FileNotFoundException)
            {
                continue;
            }
        }

        var recent = entries.OrderByDescending(entry => entry.Time).GroupBy(entry => (entry.Activity, entry.Detail, entry.SizeBytes)).Take(EventLimit).Select(group =>
        {
            var latest = group.First();

            return latest.Occurrences is not null ? latest with { Occurrences = group.Count() } : latest;
        }).ToArray();

        return new LogReadResult(recent);
    }

    private static IEnumerable<string> LogPaths(string path)
    {
        yield return path;

        var directory = Path.GetDirectoryName(path)!;

        if (Directory.Exists(directory))
        {
            var prefix = Path.GetFileName(path) + ".archive-";
            var archive = new Regex($"^{Regex.Escape(prefix)}[0-9]{{21}}-[a-f0-9]{{32}}$", RegexOptions.CultureInvariant);

            foreach (var file in Directory.EnumerateFiles(directory, prefix + "*").Where(file => archive.IsMatch(Path.GetFileName(file))).OrderDescending(StringComparer.Ordinal).Take(2))
            {
                yield return file;
            }
        }
    }

    private LogEntry? ParseGeneral(LogLine line)
    {
        var message = line.Message;
        var isPlaylistActivity = line.Category switch
        {
            "DotNetLab.M3UProxyApp.Web.PlaylistConnectionCheck" or "DotNetLab.M3UProxyApp.DownloadRefreshCoordinator" => true,
            "DotNetLab.M3UProxyApp.ProxyRequestLogger" => hasPlaylistNamedUnknown || unassignedRequest.IsMatch(message) is false,
            "DotNetLab.M3UProxyApp.Download" => message.StartsWith("Download completed job=", StringComparison.Ordinal) || message.StartsWith("Download failed job=", StringComparison.Ordinal) || message.StartsWith("Download cancelled job=", StringComparison.Ordinal) || message.StartsWith("Downloaded file name=", StringComparison.Ordinal),
            "DotNetLab.M3UProxyApp.Proxy" => message.StartsWith("Downloaded file name=", StringComparison.Ordinal) || message.StartsWith("Proxy request failed source=", StringComparison.Ordinal),
            _ => false
        };
        var isRequestDiagnostic = line.Category is "Microsoft.AspNetCore.Hosting.Diagnostics" || line.Category.StartsWith("Microsoft.AspNetCore.Routing.", StringComparison.Ordinal) || line.Category.StartsWith("Microsoft.AspNetCore.Http.Result.", StringComparison.Ordinal);

        return isPlaylistActivity || isRequestDiagnostic ? null : new LogEntry(line.Time, line.Level, message);
    }

    private static LogLine? ReadLine(string line)
    {
        var timestampEnd = line.IndexOf(' ');
        var levelEnd = line.IndexOf(']');
        var categoryStart = line.IndexOf("] ", StringComparison.Ordinal) + 2;
        var categoryEnd = line.IndexOf(' ', categoryStart);

        if (timestampEnd < 0 || levelEnd <= timestampEnd + 2 || categoryEnd < 0 || categoryStart != levelEnd + 2 || line[timestampEnd + 1] is not '[' || DateTimeOffset.TryParseExact(line.AsSpan(0, timestampEnd), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) is false)
        {
            return null;
        }

        return new LogLine(time, line[(timestampEnd + 2)..levelEnd], line[categoryStart..categoryEnd], line[(categoryEnd + 1)..]);
    }

    private static LogEntry? ParsePlaylist(LogLine line, Regex download, Regex connection, Regex response, string? epgJob)
    {
        var (time, _, category, message) = line;

        if (category is "DotNetLab.M3UProxyApp.Download" or "DotNetLab.M3UProxyApp.DownloadRefreshCoordinator")
        {
            var match = download.Match(message);

            if (match.Success)
            {
                var activity = match.Groups["job"].Value == epgJob ? "EPG download" : "M3U download";

                if (match.Groups["action"].Value is "completed" && long.TryParse(match.Groups["bytes"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes))
                {
                    return new LogEntry(time, activity, "Completed") { SizeBytes = bytes };
                }

                var detail = match.Groups["action"].Value switch
                {
                    "completed" => "Completed",
                    "failed" => DescribeDownloadError(match),
                    "cancelled" => "Cancelled",
                    _ => "Timed out"
                };

                return new LogEntry(time, activity, detail);
            }
        }

        if (category is "DotNetLab.M3UProxyApp.Web.PlaylistConnectionCheck")
        {
            var match = connection.Match(message);

            if (match.Success)
            {
                var status = match.Groups["status"].Value;
                var upstream = match.Groups["upstream"].Value;
                var detail = status is "200" ? "Succeeded" : upstream.Length > 0 ? $"Failed · upstream HTTP {upstream}" : $"Failed · HTTP {status}";

                return new LogEntry(time, "Connection check", detail);
            }
        }

        if (category is "DotNetLab.M3UProxyApp.ProxyRequestLogger")
        {
            var match = response.Match(message);

            if (match.Success)
            {
                if (DescribeRequestError(time, match, includePlaylist: false) is { } error)
                {
                    return error;
                }

                var activity = match.Groups["operation"].Value switch { "M3U playlist" => "M3U request", "XMLTV EPG" => "EPG request", _ => "Proxy request" };
                var status = match.Groups["status"].Value;
                var outcome = match.Groups["outcome"].Value;

                if (outcome is "aborted")
                {
                    return new LogEntry(time, activity, "Client disconnected");
                }

                if (outcome is "failed")
                {
                    return new LogEntry(time, activity, "Request failed after the response started");
                }

                if (activity is not "Proxy request" && status[0] is '2')
                {
                    var detail = match.Groups["cache"].Value switch { "SERVER_REFRESH" => "Served after refresh", "CACHE" => "Served from local cache", _ when match.Groups["source"].Value is "UPSTREAM" => "Served from upstream", _ => "Served locally" };

                    return new LogEntry(time, activity, detail);
                }
            }
        }

        return null;
    }

    private static LogEntry? ParseLocalPlaylist(LogLine line, Regex response, Regex scan)
    {
        if (line.Category is "DotNetLab.M3UProxyApp.LocalVod.VodLibrary" && scan.IsMatch(line.Message))
        {
            return new LogEntry(line.Time, "Movie folder scan", line.Message);
        }

        if (line.Category is not "DotNetLab.M3UProxyApp.ProxyRequestLogger" || response.Match(line.Message) is not { Success: true } match)
        {
            return null;
        }

        if (DescribeRequestError(line.Time, match, includePlaylist: false) is { } error)
        {
            return error;
        }

        var detail = match.Groups["outcome"].Value switch
        {
            "aborted" => "Client disconnected",
            "failed" => "Request failed after the response started",
            _ => $"Served locally · HTTP {match.Groups["status"].Value}"
        };

        return new LogEntry(line.Time, match.Groups["operation"].Value, detail);
    }

    private static LogEntry? DescribeRequestError(DateTimeOffset time, Match match, bool includePlaylist)
    {
        if (match.Success is false || match.Groups["status"].ValueSpan[0] is not ('4' or '5'))
        {
            return null;
        }

        var operation = match.Groups["operation"].Value;
        var activity = includePlaylist ? $"{match.Groups["playlist"].Value} · {operation}" : operation;
        var status = match.Groups["status"].Value;
        var code = match.Groups["reason"].Value;
        var origin = code.Length is 0 && match.Groups["source"].Value is "UPSTREAM" ? "Upstream" : "Proxy";
        var explanation = code switch
        {
            "unknown_credentials" => "Unknown username or password",
            "missing_file" => "Local file is missing",
            "file_access_denied" => "Access to a local file was denied",
            "timeout" => "Request timed out",
            "proxy_exception" => "Proxy could not complete the request",
            _ => ReasonPhrases.GetReasonPhrase(int.Parse(status, CultureInfo.InvariantCulture))
        };

        return new LogEntry(time, activity, explanation.Length is 0 ? $"{origin} HTTP {status}" : $"{origin} HTTP {status} · {explanation}") { Occurrences = 1 };
    }

    private static string DescribeDownloadError(Match match)
    {
        var http = Regex.Match(match.Groups["error"].Value, @"^ The server returned HTTP ([0-9]{3})\.$", RegexOptions.CultureInvariant);

        return http.Success ? $"Failed · upstream HTTP {http.Groups[1].Value}" : match.Groups["exception"].Value switch
        {
            "TimeoutException" => "Failed · timed out",
            "IOException" or "UnauthorizedAccessException" => "Failed · file access error",
            _ => "Failed"
        };
    }

    private sealed record LogLine(DateTimeOffset Time, string Level, string Category, string Message);
}

internal sealed record LogEntry(DateTimeOffset Time, string Activity, string Detail)
{
    public long? SizeBytes { get; init; }
    public int? Occurrences { get; init; }
}

internal sealed record LogReadResult(IReadOnlyList<LogEntry> Entries, string? Message = null);
