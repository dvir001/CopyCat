using System.IO.Compression;
using System.Text;
using System.Text.Json;

using Myriad.Cache;
using Myriad.Rest;
using Myriad.Rest.Exceptions;
using Myriad.Rest.Types;
using Myriad.Types;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using NodaTime.Text;

using PluralKit.Core;

using Serilog;

namespace PluralKit.Bot;

public class ApplicationCommandAdmin
{
    private const int MaxInlineMessageLength = 1900;
    private const int MaxDmAttachmentBytes = 10 * 1024 * 1024;

    private readonly BotConfig _config;
    private readonly DiscordApiClient _rest;
    private readonly IDiscordCache _cache;
    private readonly ModelRepository _repo;
    private readonly ILogger _logger;

    public ApplicationCommandAdmin(BotConfig config, DiscordApiClient rest, IDiscordCache cache,
                                   ModelRepository repo, ILogger logger)
    {
        _config = config;
        _rest = rest;
        _cache = cache;
        _repo = repo;
        _logger = logger.ForContext<ApplicationCommandAdmin>();
    }

    public async Task Handle(InteractionContext ctx)
    {
        EnsureAuthorized(ctx);

        if (ctx.GuildId != 0)
            throw new PKError("Admin commands can only be run in private DMs with the bot.");

        var subcommand = ctx.Event.Data?.Options?.FirstOrDefault()
            ?? throw new PKError("Missing admin subcommand.");

        switch (subcommand.Name.ToLowerInvariant())
        {
            case "servers":
                await HandleServers(ctx);
                break;
            case "transfer":
                await HandleTransfer(ctx, subcommand.Options);
                break;
            case "export":
                await HandleExport(ctx, subcommand.Options);
                break;
            case "leave":
                await HandleLeave(ctx, subcommand.Options);
                break;
            default:
                throw new PKError($"Unknown admin subcommand `{subcommand.Name}`.");
        }
    }

    private void EnsureAuthorized(InteractionContext ctx)
    {
        var ownerIds = _config.GetOwnerIds();
        if (ownerIds.Count == 0 || !ownerIds.Contains(ctx.User.Id))
            throw new PKError("You are not authorized to run admin commands.");
    }

    private async Task HandleServers(InteractionContext ctx)
    {
        await ctx.Defer(ephemeral: false);

        var currentGuilds = await FetchAllCurrentGuilds();
        try
        {
            await _repo.UpsertKnownGuilds(currentGuilds.Select(g => (g.Id, g.Name)));
        }
        catch (Exception e)
        {
            _logger.Warning(e, "Failed to refresh known guild names during /admin servers");
        }

        var summaries = await _repo.GetAllGuildDataSummaries();
        var currentIds = currentGuilds.Select(g => g.Id).ToHashSet();
        var leftGuildIds = summaries.Keys.Where(id => !currentIds.Contains(id)).ToArray();
        var knownNames = await _repo.GetKnownGuildNames(leftGuildIds);

        var formatted = FormatServerList(currentGuilds, summaries, knownNames);
        if (formatted.AttachmentText == null)
        {
            await ctx.EditReply(formatted.Content);
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(formatted.AttachmentText);
        using var stream = new MemoryStream(bytes);
        var file = new MultipartFile("servers.txt", stream, "CopyCat server list", null, null, ContentType: "text/plain");
        await ctx.EditReply(formatted.Content, files: new[] { file });
    }

    private async Task HandleTransfer(InteractionContext ctx, ApplicationCommandInteractionDataOption[]? options)
    {
        var fromServerId = ParseServerId(options, "from_server_id");
        var toServerId = ParseServerId(options, "to_server_id");

        if (fromServerId == toServerId)
            throw new PKError("Source and target server IDs must be different.");

        await ctx.Defer(ephemeral: false);

        var result = await _repo.TransferGuildData(fromServerId, toServerId);
        if (result.TotalMoved == 0)
        {
            await ctx.EditReply($"No saved data found for server `{fromServerId}`.");
            return;
        }

        var breakdown = FormatTableCounts(
            result.ServerConfigMoved,
            result.SystemGuildMoved,
            result.MemberGuildMoved,
            result.AutoproxyMoved,
            result.MessagesMoved,
            result.CommandMessagesMoved);

        await ctx.EditReply(
            $"{Emojis.Success} Moved **{result.TotalMoved}** saved row(s) from server `{fromServerId}` to `{toServerId}` ({breakdown}).");
    }

    private async Task HandleExport(InteractionContext ctx, ApplicationCommandInteractionDataOption[]? options)
    {
        var serverId = ParseServerId(options, "server_id");

        await ctx.Defer(ephemeral: false);

        var serverName = await ResolveServerName(serverId);
        var export = await _repo.ExportGuildData(serverId, serverName);
        if (export.TotalRows == 0)
        {
            await ctx.EditReply($"No saved data found for server `{serverId}`.");
            return;
        }

        var zipBytes = BuildExportZip(export);
        if (zipBytes.Length > MaxDmAttachmentBytes)
            throw new PKError(
                $"Export archive for server `{serverId}` is too large for a Discord DM attachment ({zipBytes.Length / (1024.0 * 1024.0):F1} MiB > {MaxDmAttachmentBytes / (1024 * 1024)} MiB).");

        var timestamp = export.ExportedAt.ToDateTimeUtc().ToString("yyyyMMdd-HHmmss");
        var fileName = $"server-{serverId}-{timestamp}.zip";
        var breakdown = FormatTableCounts(
            export.ServerConfig != null ? 1 : 0,
            export.SystemGuild.Count,
            export.MemberGuild.Count,
            export.Autoproxy.Count,
            export.Messages.Count,
            export.CommandMessages.Count);
        var label = !string.IsNullOrWhiteSpace(serverName)
            ? $"**{serverName}** (`{serverId}`)"
            : $"`{serverId}`";

        try
        {
            using var stream = new MemoryStream(zipBytes);
            var file = new MultipartFile(fileName, stream, $"Saved data export for server {serverId}", null, null,
                ContentType: "application/zip");
            await ctx.EditReply(
                $"{Emojis.Success} Exported **{export.TotalRows}** row(s) for server {label} ({breakdown}).",
                files: new[] { file });
        }
        catch (RequestEntityTooLargeException)
        {
            throw new PKError(
                $"Discord rejected the export archive for server `{serverId}` because it exceeds the upload size limit.");
        }
    }

    private async Task HandleLeave(InteractionContext ctx, ApplicationCommandInteractionDataOption[]? options)
    {
        var serverId = ParseServerId(options, "server_id");

        await ctx.Defer(ephemeral: false);

        var guildName = await ResolveCurrentGuildName(serverId);
        if (!string.IsNullOrWhiteSpace(guildName))
        {
            try
            {
                await _repo.UpsertKnownGuild(serverId, guildName);
            }
            catch (Exception e)
            {
                _logger.Warning(e, "Failed to persist known guild name before leaving {GuildId}", serverId);
            }
        }

        try
        {
            await _rest.LeaveGuild(serverId);
        }
        catch (NotFoundException)
        {
            throw new PKError($"Bot is not currently in server `{serverId}`.");
        }

        await _cache.RemoveGuild(serverId);

        var remaining = await _repo.GetGuildDataSummary(serverId);
        var label = !string.IsNullOrWhiteSpace(guildName)
            ? $"**{guildName}** (`{serverId}`)"
            : $"`{serverId}`";

        var dataNote = remaining.TotalRows > 0
            ? $" Note: **{remaining.TotalRows}** saved database row(s) still remain ({FormatSummaryBreakdown(remaining)})."
            : " No saved database data remains for this server.";

        await ctx.EditReply($"{Emojis.Success} Left server {label}.{dataNote}");
    }

    private async Task<List<PartialGuild>> FetchAllCurrentGuilds()
    {
        var guilds = new List<PartialGuild>();
        ulong? after = null;

        while (true)
        {
            var page = await _rest.GetCurrentUserGuilds(after, 200);
            if (page == null || page.Length == 0)
                break;

            guilds.AddRange(page);
            if (page.Length < 200)
                break;

            after = page[^1].Id;
        }

        return guilds;
    }

    private async Task<string?> ResolveCurrentGuildName(ulong serverId)
    {
        var cached = await _cache.TryGetGuild(serverId);
        if (!string.IsNullOrWhiteSpace(cached?.Name))
            return cached.Name;

        try
        {
            var fetched = await _rest.GetGuild(serverId);
            if (!string.IsNullOrWhiteSpace(fetched?.Name))
                return fetched.Name;
        }
        catch (DiscordRequestException)
        {
            // Ignore lookup failures; LeaveGuild will still report NotFound if not in guild.
        }

        return null;
    }

    private async Task<string?> ResolveServerName(ulong serverId)
    {
        var liveName = await ResolveCurrentGuildName(serverId);
        if (!string.IsNullOrWhiteSpace(liveName))
            return liveName;

        var known = await _repo.GetKnownGuildNames(new[] { serverId });
        return known.TryGetValue(serverId, out var name) ? name : null;
    }

    public static (string Content, string? AttachmentText) FormatServerList(
        IReadOnlyCollection<PartialGuild> currentGuilds,
        IReadOnlyDictionary<ulong, GuildDataSummary> summaries,
        IReadOnlyDictionary<ulong, string> knownNames,
        int maxInlineLength = MaxInlineMessageLength)
    {
        var currentIds = currentGuilds.Select(g => g.Id).ToHashSet();
        var sortedCurrent = currentGuilds
            .OrderBy(g => g.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Id)
            .ToList();

        var leftEntries = summaries.Values
            .Where(s => !currentIds.Contains(s.GuildId) && s.TotalRows > 0)
            .Select(s => (
                Summary: s,
                Name: knownNames.TryGetValue(s.GuildId, out var n) && !string.IsNullOrWhiteSpace(n) ? n : null
            ))
            .OrderBy(x => x.Name == null ? 1 : 0)
            .ThenBy(x => x.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Summary.GuildId)
            .ToList();

        var md = new StringBuilder();
        md.AppendLine($"**Current servers ({sortedCurrent.Count})**");
        if (sortedCurrent.Count == 0)
        {
            md.AppendLine("- *(none)*");
        }
        else
        {
            foreach (var guild in sortedCurrent)
            {
                var name = string.IsNullOrWhiteSpace(guild.Name) ? "(unnamed)" : guild.Name;
                if (summaries.TryGetValue(guild.Id, out var summary) && summary.TotalRows > 0)
                    md.AppendLine($"- **{name}** (`{guild.Id}`) — {summary.TotalRows} saved row(s): {FormatSummaryBreakdown(summary)}");
                else
                    md.AppendLine($"- **{name}** (`{guild.Id}`) — no saved data");
            }
        }

        md.AppendLine();
        md.AppendLine($"**Left servers with saved data ({leftEntries.Count})**");
        if (leftEntries.Count == 0)
        {
            md.AppendLine("- *(none)*");
        }
        else
        {
            foreach (var (summary, name) in leftEntries)
            {
                var label = name != null ? $"**{name}**" : "*(unknown name)*";
                md.AppendLine($"- {label} (`{summary.GuildId}`) — {summary.TotalRows} saved row(s): {FormatSummaryBreakdown(summary)}");
            }
        }

        var fullMarkdown = md.ToString().TrimEnd();
        if (fullMarkdown.Length <= maxInlineLength)
            return (fullMarkdown, null);

        var plain = new StringBuilder();
        plain.AppendLine($"Current servers ({sortedCurrent.Count})");
        if (sortedCurrent.Count == 0)
        {
            plain.AppendLine("- (none)");
        }
        else
        {
            foreach (var guild in sortedCurrent)
            {
                var name = string.IsNullOrWhiteSpace(guild.Name) ? "(unnamed)" : guild.Name;
                if (summaries.TryGetValue(guild.Id, out var summary) && summary.TotalRows > 0)
                    plain.AppendLine($"- {name} ({guild.Id}) - {summary.TotalRows} saved row(s): {FormatSummaryBreakdown(summary)}");
                else
                    plain.AppendLine($"- {name} ({guild.Id}) - no saved data");
            }
        }

        plain.AppendLine();
        plain.AppendLine($"Left servers with saved data ({leftEntries.Count})");
        if (leftEntries.Count == 0)
        {
            plain.AppendLine("- (none)");
        }
        else
        {
            foreach (var (summary, name) in leftEntries)
            {
                var label = name ?? "(unknown name)";
                plain.AppendLine($"- {label} ({summary.GuildId}) - {summary.TotalRows} saved row(s): {FormatSummaryBreakdown(summary)}");
            }
        }

        var summaryMsg =
            $"Found **{sortedCurrent.Count}** current server(s) and **{leftEntries.Count}** left server(s) with saved data. Full list attached.";
        return (summaryMsg, plain.ToString());
    }

    public static byte[] BuildExportZip(GuildDataExport export)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var manifest = new JObject
            {
                ["schema_version"] = 1,
                ["exported_at"] = InstantPattern.ExtendedIso.Format(export.ExportedAt),
                ["server_id"] = export.GuildId.ToString(),
                ["server_name"] = export.GuildName,
                ["counts"] = new JObject
                {
                    ["servers"] = export.ServerConfig != null ? 1 : 0,
                    ["system_guild"] = export.SystemGuild.Count,
                    ["member_guild"] = export.MemberGuild.Count,
                    ["autoproxy"] = export.Autoproxy.Count,
                    ["messages"] = export.Messages.Count,
                    ["command_messages"] = export.CommandMessages.Count,
                }
            };
            WriteJsonEntry(archive, "manifest.json", manifest);

            JToken serverJson = export.ServerConfig == null
                ? JValue.CreateNull()
                : new JObject
                {
                    ["id"] = export.ServerConfig.Id.ToString(),
                    ["log_channel"] = export.ServerConfig.LogChannel?.ToString(),
                    ["log_blacklist"] = new JArray((export.ServerConfig.LogBlacklist ?? Array.Empty<ulong>()).Select(id => id.ToString())),
                    ["blacklist"] = new JArray((export.ServerConfig.Blacklist ?? Array.Empty<ulong>()).Select(id => id.ToString())),
                    ["log_cleanup_enabled"] = export.ServerConfig.LogCleanupEnabled,
                    ["invalid_command_response_enabled"] = export.ServerConfig.InvalidCommandResponseEnabled,
                    ["require_system_tag"] = export.ServerConfig.RequireSystemTag,
                    ["suppress_notifications"] = export.ServerConfig.SuppressNotifications,
                };
            WriteJsonEntry(archive, "server.json", serverJson);

            var systemGuildJson = new JArray(export.SystemGuild.Select(row => new JObject
            {
                ["system"] = row.System.Value,
                ["system_hid"] = row.SystemHid,
                ["guild"] = row.Guild.ToString(),
                ["proxy_enabled"] = row.ProxyEnabled,
                ["tag"] = row.Tag,
                ["tag_enabled"] = row.TagEnabled,
                ["avatar_url"] = row.AvatarUrl,
                ["display_name"] = row.DisplayName,
                ["name_format"] = row.NameFormat,
            }));
            WriteJsonEntry(archive, "system_guild.json", systemGuildJson);

            var memberGuildJson = new JArray(export.MemberGuild.Select(row => new JObject
            {
                ["member"] = row.Member.Value,
                ["member_hid"] = row.MemberHid,
                ["system"] = row.System?.Value,
                ["guild"] = row.Guild.ToString(),
                ["display_name"] = row.DisplayName,
                ["avatar_url"] = row.AvatarUrl,
                ["keep_proxy"] = row.KeepProxy,
            }));
            WriteJsonEntry(archive, "member_guild.json", memberGuildJson);

            var autoproxyJson = new JArray(export.Autoproxy.Select(row => new JObject
            {
                ["system"] = row.System.Value,
                ["system_hid"] = row.SystemHid,
                ["channel_id"] = row.ChannelId.ToString(),
                ["guild_id"] = row.GuildId.ToString(),
                ["autoproxy_mode"] = row.AutoproxyMode.ToString().ToLowerInvariant(),
                ["autoproxy_member"] = row.AutoproxyMember?.Value,
                ["autoproxy_member_hid"] = row.AutoproxyMemberHid,
                ["last_latch_timestamp"] = row.LastLatchTimestamp.HasValue
                    ? InstantPattern.ExtendedIso.Format(row.LastLatchTimestamp.Value)
                    : null,
            }));
            WriteJsonEntry(archive, "autoproxy.json", autoproxyJson);

            var messagesJson = new JArray(export.Messages.Select(row => new JObject
            {
                ["mid"] = row.Mid.ToString(),
                ["guild"] = row.Guild?.ToString(),
                ["channel"] = row.Channel.ToString(),
                ["member"] = row.Member?.Value,
                ["sender"] = row.Sender.ToString(),
                ["original_mid"] = row.OriginalMid?.ToString(),
            }));
            WriteJsonEntry(archive, "messages.json", messagesJson);

            var commandMessagesJson = new JArray(export.CommandMessages.Select(row => new JObject
            {
                ["mid"] = row.Mid.ToString(),
                ["guild"] = row.Guild.ToString(),
                ["channel"] = row.Channel.ToString(),
                ["sender"] = row.Sender.ToString(),
                ["original_mid"] = row.OriginalMid.ToString(),
            }));
            WriteJsonEntry(archive, "command_messages.json", commandMessagesJson);
        }

        return ms.ToArray();
    }

    private static void WriteJsonEntry(ZipArchive archive, string entryName, JToken payload)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(payload.ToString(Formatting.Indented));
    }

    public static ulong ParseServerId(ApplicationCommandInteractionDataOption[]? options, string optionName)
    {
        var raw = GetOptionalStringOption(options, optionName).Trim();
        if (!ulong.TryParse(raw, out var id) || id == 0)
            throw new PKError($"`{optionName}` must be a valid Discord server ID.");
        return id;
    }

    private static string GetOptionalStringOption(ApplicationCommandInteractionDataOption[]? options, string optionName)
    {
        var option = options?.FirstOrDefault(o => string.Equals(o.Name, optionName, StringComparison.OrdinalIgnoreCase));
        if (option == null)
            return string.Empty;

        return option.Value switch
        {
            string s => s,
            JsonElement e when e.ValueKind == JsonValueKind.String => e.GetString() ?? string.Empty,
            JsonElement e => e.ToString() ?? string.Empty,
            _ => option.Value?.ToString() ?? string.Empty
        };
    }

    private static string FormatSummaryBreakdown(GuildDataSummary summary) =>
        FormatTableCounts(
            summary.ServerConfigCount,
            summary.SystemGuildCount,
            summary.MemberGuildCount,
            summary.AutoproxyCount,
            summary.MessageCount,
            summary.CommandMessageCount);

    private static string FormatTableCounts(int servers, int systemGuild, int memberGuild, int autoproxy,
                                            int messages, int commandMessages)
    {
        var parts = new List<string>();
        if (servers > 0) parts.Add($"{servers} server config");
        if (systemGuild > 0) parts.Add($"{systemGuild} system_guild");
        if (memberGuild > 0) parts.Add($"{memberGuild} member_guild");
        if (autoproxy > 0) parts.Add($"{autoproxy} autoproxy");
        if (messages > 0) parts.Add($"{messages} messages");
        if (commandMessages > 0) parts.Add($"{commandMessages} command_messages");
        return string.Join(", ", parts);
    }
}