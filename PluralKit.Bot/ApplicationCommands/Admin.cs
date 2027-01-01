using System.Collections.Concurrent;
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

using NodaTime;
using NodaTime.Text;

using PluralKit.Core;

using Serilog;

namespace PluralKit.Bot;

public class ApplicationCommandAdmin
{
    private const int MaxInlineMessageLength = 1900;
    private const int DefaultMaxDmAttachmentBytes = 10 * 1024 * 1024;
    private const string TransferConfirmPrefix = "admin-transfer:";
    private const string LeaveConfirmPrefix = "admin-leave:";
    private const string CancelConfirmPrefix = "admin-cancel:";
    private static readonly Duration ConfirmationTimeout = Duration.FromMinutes(5);

    // Guards against concurrent double-clicks on stateless confirmation buttons.
    private static readonly ConcurrentDictionary<ulong, byte> ActedMessages = new();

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

    public static bool HandlesComponent(string customId) =>
        customId.StartsWith(TransferConfirmPrefix, StringComparison.Ordinal)
        || customId.StartsWith(LeaveConfirmPrefix, StringComparison.Ordinal)
        || customId.StartsWith(CancelConfirmPrefix, StringComparison.Ordinal);

    public async Task Handle(InteractionContext ctx)
    {
        EnsureAuthorizedDm(ctx);

        var subcommand = ctx.Event.Data?.Options?.FirstOrDefault()
            ?? throw new PKError("Missing admin subcommand.");

        switch (subcommand.Name.ToLowerInvariant())
        {
            case "servers":
                await HandleServers(ctx, subcommand.Options);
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

    public async Task Autocomplete(InteractionContext ctx)
    {
        if (ctx.GuildId != 0 || !_config.GetOwnerIds().Contains(ctx.User.Id))
        {
            await ctx.RespondAutocomplete();
            return;
        }

        var subcommand = ctx.Event.Data?.Options?.FirstOrDefault();
        var focused = subcommand?.Options?.FirstOrDefault(o => o.Focused == true);
        if (subcommand == null || focused == null)
        {
            await ctx.RespondAutocomplete();
            return;
        }

        var query = focused.Value?.ToString()?.Trim() ?? string.Empty;
        var subName = subcommand.Name.ToLowerInvariant();
        var optName = focused.Name.ToLowerInvariant();

        if ((subName == "transfer" && optName == "target_server")
            || (subName == "leave" && optName == "server"))
        {
            var currentGuilds = await FetchAllCurrentGuilds();
            var choices = BuildActiveServerChoices(currentGuilds, query);
            await ctx.RespondAutocomplete(choices);
            return;
        }

        if ((subName == "transfer" && optName == "source_server")
            || (subName == "export" && optName == "server"))
        {
            var currentGuilds = await FetchAllCurrentGuilds();
            var summaries = await _repo.GetAllGuildDataSummaries();
            var currentIds = currentGuilds.Select(g => g.Id).ToHashSet();
            var leftIds = summaries.Keys.Where(id => !currentIds.Contains(id)).ToArray();
            var knownNames = await _repo.GetKnownGuildNames(leftIds);
            var choices = BuildDataServerChoices(currentGuilds, summaries, knownNames, query);
            await ctx.RespondAutocomplete(choices);
            return;
        }

        await ctx.RespondAutocomplete();
    }

    public async Task HandleComponent(InteractionContext ctx)
    {
        EnsureAuthorizedDm(ctx);

        var customId = ctx.CustomId ?? string.Empty;
        var messageId = ctx.Event.Message?.Id ?? 0;

        if (customId.StartsWith(CancelConfirmPrefix, StringComparison.Ordinal))
        {
            var expectedOwner = ParseSingleOwnerId(customId, CancelConfirmPrefix);
            if (ctx.User.Id != expectedOwner)
                throw new PKError("Only the bot owner who started this action can use these buttons.");

            if (messageId != 0 && !ActedMessages.TryAdd(messageId, 0))
            {
                await ctx.Ignore();
                return;
            }

            await ctx.Ignore();
            await ctx.EditReply("Canceled; no changes were made.", components: Array.Empty<MessageComponent>());
            return;
        }

        if (customId.StartsWith(TransferConfirmPrefix, StringComparison.Ordinal))
        {
            await HandleTransferConfirm(ctx, customId, messageId);
            return;
        }

        if (customId.StartsWith(LeaveConfirmPrefix, StringComparison.Ordinal))
        {
            await HandleLeaveConfirm(ctx, customId, messageId);
            return;
        }
    }

    private void EnsureAuthorizedDm(InteractionContext ctx)
    {
        if (ctx.GuildId != 0)
            throw new PKError("Admin commands can only be run in private DMs with the bot.");

        var ownerIds = _config.GetOwnerIds();
        if (ownerIds.Count == 0 || !ownerIds.Contains(ctx.User.Id))
            throw new PKError("You are not authorized to run admin commands.");
    }

    private async Task HandleServers(InteractionContext ctx, ApplicationCommandInteractionDataOption[]? options)
    {
        var status = GetOptionalStringOption(options, "status").Trim().ToLowerInvariant();
        if (status != "active" && status != "left")
            status = "all";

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

        var formatted = FormatServerList(currentGuilds, summaries, knownNames, status);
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
        var sourceId = ParseServerId(options, "source_server");
        var targetId = ParseServerId(options, "target_server");
        var conflictMode = GetOptionalStringOption(options, "on_conflict").Trim().ToLowerInvariant();
        var overwrite = conflictMode == "overwrite";

        if (sourceId == targetId)
            throw new PKError("Source and destination server IDs must be different.");

        await ctx.Defer(ephemeral: false);

        var targetName = await ResolveCurrentGuildName(targetId);
        if (targetName == null)
            throw new PKError($"The bot is not currently in destination server `{targetId}`. Invite the bot to that server first.");

        var summary = await _repo.GetGuildDataSummary(sourceId);
        if (summary.TotalRows == 0)
            throw new PKError($"No saved data found for server `{sourceId}`.");

        var sourceLiveName = await ResolveCurrentGuildName(sourceId);
        var sourceKnownName = sourceLiveName ?? await ResolveStoredGuildName(sourceId);
        var sourceLabel = FormatServerLabel(sourceId, sourceLiveName, sourceKnownName);
        var targetLabel = FormatServerLabel(targetId, targetName, null);

        var conflicts = await _repo.GetTransferConflicts(sourceId, targetId);
        var destructive = overwrite && conflicts.TotalConflicts > 0;
        var modeText = overwrite ? "Overwrite destination settings" : "Skip conflicting settings";

        var prompt = new StringBuilder();
        prompt.AppendLine("**Transfer server data?**");
        prompt.AppendLine($"**From**: {sourceLabel}");
        prompt.AppendLine($"**To**: {targetLabel}");
        prompt.AppendLine($"**Data**: {summary.TotalRows} saved row(s) ({FormatSummaryBreakdown(summary)})");
        prompt.AppendLine($"**Setting conflicts**: {conflicts.TotalConflicts}");
        prompt.AppendLine($"**Conflict mode**: {modeText}");
        if (destructive)
        {
            prompt.AppendLine();
            prompt.Append("Conflicting settings in the destination server will be overwritten permanently.");
        }

        var modeToken = overwrite ? "overwrite" : "skip";
        var buttons = BuildConfirmationButtons(
            "Transfer data",
            $"{TransferConfirmPrefix}{ctx.User.Id}:{sourceId}:{targetId}:{modeToken}",
            destructive ? ButtonStyle.Danger : ButtonStyle.Primary,
            ctx.User.Id);

        await ctx.EditReply(prompt.ToString().TrimEnd(), components: buttons);
    }

    private async Task HandleTransferConfirm(InteractionContext ctx, string customId, ulong messageId)
    {
        var parts = customId[TransferConfirmPrefix.Length..].Split(':');
        if (parts.Length != 4
            || !ulong.TryParse(parts[0], out var expectedOwner)
            || !BotConfig.TryParseSnowflake(parts[1], out var sourceId)
            || !BotConfig.TryParseSnowflake(parts[2], out var targetId)
            || (parts[3] != "skip" && parts[3] != "overwrite"))
            throw new PKError("Invalid confirmation button payload.");

        if (ctx.User.Id != expectedOwner)
            throw new PKError("Only the bot owner who started this transfer can confirm it.");

        if (IsExpired(messageId))
        {
            await ctx.Ignore();
            await ctx.EditReply("Transfer request expired; no server data was moved.",
                components: Array.Empty<MessageComponent>());
            return;
        }

        if (messageId != 0 && !ActedMessages.TryAdd(messageId, 0))
        {
            await ctx.Ignore();
            return;
        }

        await ctx.Ignore();

        var targetName = await ResolveCurrentGuildName(targetId);
        if (targetName == null)
        {
            await ctx.EditReply(
                $"{Emojis.Error} The bot is no longer in destination server `{targetId}`.",
                components: Array.Empty<MessageComponent>());
            return;
        }

        var overwrite = parts[3] == "overwrite";
        var result = await _repo.TransferGuildData(sourceId, targetId, overwrite);
        if (result.TotalMoved == 0 && result.SkippedCount == 0)
        {
            await ctx.EditReply(
                $"No saved data found for server `{sourceId}`.",
                components: Array.Empty<MessageComponent>());
            return;
        }

        var lines = new List<string>();
        if (result.TotalMoved > 0)
        {
            var breakdown = FormatTableCounts(
                result.ServerConfigMoved,
                result.SystemGuildMoved,
                result.MemberGuildMoved,
                result.AutoproxyMoved,
                result.MessagesMoved,
                result.CommandMessagesMoved);
            lines.Add($"{Emojis.Success} Moved **{result.TotalMoved}** saved row(s) from server `{sourceId}` to `{targetId}` ({breakdown}).");
        }
        else
        {
            lines.Add($"No rows were moved from server `{sourceId}` to `{targetId}`.");
        }

        if (result.OverwrittenCount > 0)
            lines.Add($"Overwrote **{result.OverwrittenCount}** conflicting destination setting row(s).");
        if (result.SkippedCount > 0)
            lines.Add($"Skipped **{result.SkippedCount}** conflicting setting row(s) (left in the source server).");

        await ctx.EditReply(string.Join("\n", lines), components: Array.Empty<MessageComponent>());
    }

    private async Task HandleExport(InteractionContext ctx, ApplicationCommandInteractionDataOption[]? options)
    {
        var serverId = ParseServerId(options, "server");

        await ctx.Defer(ephemeral: false);

        var liveName = await ResolveCurrentGuildName(serverId);
        var storedName = liveName == null ? await ResolveStoredGuildName(serverId) : null;
        var serverName = liveName ?? storedName;

        var export = await _repo.ExportGuildData(serverId, serverName);
        if (export.TotalRows == 0)
        {
            await ctx.EditReply($"No saved data found for server `{serverId}`.");
            return;
        }

        var parts = BuildExportZips(export, DefaultMaxDmAttachmentBytes);
        var breakdown = FormatTableCounts(
            export.ServerConfig != null ? 1 : 0,
            export.SystemGuild.Count,
            export.MemberGuild.Count,
            export.Autoproxy.Count,
            export.Messages.Count,
            export.CommandMessages.Count);
        var label = FormatServerLabel(serverId, liveName, storedName);
        var summary = parts.Count == 1
            ? $"{Emojis.Success} Exported **{export.TotalRows}** row(s) for {label} ({breakdown})."
            : $"{Emojis.Success} Exported **{export.TotalRows}** row(s) for {label} ({breakdown}) across **{parts.Count}** ZIP files.";

        try
        {
            using (var firstStream = new MemoryStream(parts[0].Data))
            {
                var firstFile = new MultipartFile(parts[0].Filename, firstStream,
                    $"Saved data export for server {serverId}", null, null, ContentType: "application/zip");
                await ctx.EditReply(summary, files: new[] { firstFile });
            }

            for (var i = 1; i < parts.Count; i++)
            {
                using var partStream = new MemoryStream(parts[i].Data);
                var partFile = new MultipartFile(parts[i].Filename, partStream,
                    $"Saved data export part {i + 1}/{parts.Count} for server {serverId}", null, null,
                    ContentType: "application/zip");
                await ctx.SendFollowup($"Part {i + 1}/{parts.Count}", files: new[] { partFile });
            }
        }
        catch (RequestEntityTooLargeException)
        {
            throw new PKError(
                $"Discord rejected the export archive for server `{serverId}` because it exceeds the upload size limit.");
        }
    }

    private async Task HandleLeave(InteractionContext ctx, ApplicationCommandInteractionDataOption[]? options)
    {
        var serverId = ParseServerId(options, "server");
        var deleteData = GetOptionalBoolOption(options, "delete_data");

        await ctx.Defer(ephemeral: false);

        var guildName = await ResolveCurrentGuildName(serverId);
        if (guildName == null)
            throw new PKError($"Bot is not currently in server `{serverId}`.");

        var summary = await _repo.GetGuildDataSummary(serverId);
        var label = FormatServerLabel(serverId, guildName, null);

        var prompt = new StringBuilder();
        prompt.AppendLine("**Leave server?**");
        prompt.AppendLine($"**Server**: {label}");
        if (summary.TotalRows > 0)
        {
            prompt.AppendLine($"**Saved data**: {summary.TotalRows} row(s) ({FormatSummaryBreakdown(summary)})");
            prompt.AppendLine();
            prompt.Append(deleteData
                ? "All saved data for this server will be **permanently deleted** after leaving."
                : "Saved data will be kept in the database and can still be exported or transferred later.");
        }
        else
        {
            prompt.Append("This server has no saved data.");
        }

        var modeToken = deleteData ? "delete" : "keep";
        var buttons = BuildConfirmationButtons(
            "Leave server",
            $"{LeaveConfirmPrefix}{ctx.User.Id}:{serverId}:{modeToken}",
            ButtonStyle.Danger,
            ctx.User.Id);

        await ctx.EditReply(prompt.ToString().TrimEnd(), components: buttons);
    }

    private async Task HandleLeaveConfirm(InteractionContext ctx, string customId, ulong messageId)
    {
        var parts = customId[LeaveConfirmPrefix.Length..].Split(':');
        if (parts.Length != 3
            || !ulong.TryParse(parts[0], out var expectedOwner)
            || !BotConfig.TryParseSnowflake(parts[1], out var serverId)
            || (parts[2] != "keep" && parts[2] != "delete"))
            throw new PKError("Invalid confirmation button payload.");

        if (ctx.User.Id != expectedOwner)
            throw new PKError("Only the bot owner who started this leave request can confirm it.");

        if (IsExpired(messageId))
        {
            await ctx.Ignore();
            await ctx.EditReply("Leave request expired; the bot stayed in the server.",
                components: Array.Empty<MessageComponent>());
            return;
        }

        if (messageId != 0 && !ActedMessages.TryAdd(messageId, 0))
        {
            await ctx.Ignore();
            return;
        }

        await ctx.Ignore();

        var deleteData = parts[2] == "delete";
        var guildName = await ResolveCurrentGuildName(serverId);
        if (!deleteData && !string.IsNullOrWhiteSpace(guildName))
        {
            try
            {
                await _repo.OnGuildLeft(serverId, guildName);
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
            await ctx.EditReply(
                $"{Emojis.Error} Bot is not currently in server `{serverId}`.",
                components: Array.Empty<MessageComponent>());
            return;
        }

        await _cache.RemoveGuild(serverId);

        var label = !string.IsNullOrWhiteSpace(guildName)
            ? $"**{EscapeMarkdown(guildName)}** (`{serverId}`)"
            : $"`{serverId}`";

        if (deleteData)
        {
            var deleted = await _repo.DeleteGuildData(serverId);
            var msg = deleted.TotalRows > 0
                ? $"{Emojis.Success} Left server {label} and permanently deleted **{deleted.TotalRows}** saved row(s) ({FormatSummaryBreakdown(deleted)})."
                : $"{Emojis.Success} Left server {label}. No saved database data existed for this server.";
            await ctx.EditReply(msg, components: Array.Empty<MessageComponent>());
            return;
        }

        var remaining = await _repo.GetGuildDataSummary(serverId);
        var dataNote = remaining.TotalRows > 0
            ? $" Saved data (**{remaining.TotalRows}** row(s): {FormatSummaryBreakdown(remaining)}) remains in the database."
            : " No saved database data remains for this server.";

        await ctx.EditReply($"{Emojis.Success} Left server {label}.{dataNote}",
            components: Array.Empty<MessageComponent>());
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
            // Not in guild or inaccessible.
        }

        return null;
    }

    private async Task<string?> ResolveStoredGuildName(ulong serverId)
    {
        var known = await _repo.GetKnownGuildNames(new[] { serverId });
        return known.TryGetValue(serverId, out var name) ? name : null;
    }

    public static ApplicationCommandOption.Choice[] BuildActiveServerChoices(
        IReadOnlyCollection<PartialGuild> currentGuilds, string query)
    {
        var trimmed = query.Trim();
        return currentGuilds
            .OrderBy(g => g.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Id)
            .Where(g => string.IsNullOrEmpty(trimmed)
                || (g.Name?.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ?? false)
                || g.Id.ToString().Contains(trimmed, StringComparison.Ordinal))
            .Take(25)
            .Select(g =>
            {
                var name = string.IsNullOrWhiteSpace(g.Name) ? "(unnamed)" : g.Name;
                if (name.Length > 70) name = name[..70];
                var label = $"{name} ({g.Id})";
                if (label.Length > 100) label = label[..100];
                return new ApplicationCommandOption.Choice(label, g.Id.ToString());
            })
            .ToArray();
    }

    public static ApplicationCommandOption.Choice[] BuildDataServerChoices(
        IReadOnlyCollection<PartialGuild> currentGuilds,
        IReadOnlyDictionary<ulong, GuildDataSummary> summaries,
        IReadOnlyDictionary<ulong, string> knownNames,
        string query)
    {
        var trimmed = query.Trim();
        var liveById = currentGuilds.ToDictionary(g => g.Id, g => g.Name);

        return summaries.Values
            .Where(s => s.TotalRows > 0)
            .OrderByDescending(s => s.TotalRows)
            .ThenBy(s => s.GuildId)
            .Select(s =>
            {
                var displayName = liveById.TryGetValue(s.GuildId, out var liveName) && !string.IsNullOrWhiteSpace(liveName)
                    ? liveName
                    : $"{(knownNames.TryGetValue(s.GuildId, out var stored) && !string.IsNullOrWhiteSpace(stored) ? stored : "Unknown server")} [left]";
                return (Summary: s, DisplayName: displayName);
            })
            .Where(x => string.IsNullOrEmpty(trimmed)
                || x.DisplayName.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
                || x.Summary.GuildId.ToString().Contains(trimmed, StringComparison.Ordinal))
            .Take(25)
            .Select(x =>
            {
                var name = x.DisplayName.Length > 55 ? x.DisplayName[..55] : x.DisplayName;
                var label = $"{name} ({x.Summary.GuildId}) - {x.Summary.TotalRows} rows";
                if (label.Length > 100) label = label[..100];
                return new ApplicationCommandOption.Choice(label, x.Summary.GuildId.ToString());
            })
            .ToArray();
    }

    public static (string Content, string? AttachmentText) FormatServerList(
        IReadOnlyCollection<PartialGuild> currentGuilds,
        IReadOnlyDictionary<ulong, GuildDataSummary> summaries,
        IReadOnlyDictionary<ulong, string> knownNames,
        string status = "all",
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

        var includeActive = status is "all" or "active";
        var includeLeft = status is "all" or "left";

        var md = new StringBuilder();
        if (includeActive)
        {
            md.AppendLine($"**Active servers ({sortedCurrent.Count})**");
            if (sortedCurrent.Count == 0)
            {
                md.AppendLine("- *(none)*");
            }
            else
            {
                foreach (var guild in sortedCurrent)
                {
                    var name = string.IsNullOrWhiteSpace(guild.Name) ? "(unnamed)" : EscapeMarkdown(guild.Name);
                    if (summaries.TryGetValue(guild.Id, out var summary) && summary.TotalRows > 0)
                        md.AppendLine($"- **{name}** (`{guild.Id}`) — {summary.TotalRows} saved row(s): {FormatSummaryBreakdown(summary)}");
                    else
                        md.AppendLine($"- **{name}** (`{guild.Id}`) — no saved data");
                }
            }
        }

        if (includeActive && includeLeft)
            md.AppendLine();

        if (includeLeft)
        {
            md.AppendLine($"**Left servers with saved data ({leftEntries.Count})**");
            if (leftEntries.Count == 0)
            {
                md.AppendLine("- *(none)*");
            }
            else
            {
                foreach (var (summary, name) in leftEntries)
                {
                    var label = name != null ? $"**{EscapeMarkdown(name)}**" : "*Unknown server*";
                    md.AppendLine($"- {label} (`{summary.GuildId}`) [left] — {summary.TotalRows} saved row(s): {FormatSummaryBreakdown(summary)}");
                }
            }
        }

        var fullMarkdown = md.ToString().TrimEnd();
        if (fullMarkdown.Length <= maxInlineLength)
            return (fullMarkdown, null);

        var plain = new StringBuilder();
        if (includeActive)
        {
            plain.AppendLine($"Active servers ({sortedCurrent.Count})");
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
        }

        if (includeActive && includeLeft)
            plain.AppendLine();

        if (includeLeft)
        {
            plain.AppendLine($"Left servers with saved data ({leftEntries.Count})");
            if (leftEntries.Count == 0)
            {
                plain.AppendLine("- (none)");
            }
            else
            {
                foreach (var (summary, name) in leftEntries)
                {
                    var label = name ?? "Unknown server";
                    plain.AppendLine($"- {label} ({summary.GuildId}) [left] - {summary.TotalRows} saved row(s): {FormatSummaryBreakdown(summary)}");
                }
            }
        }

        var summaryMsg = status switch
        {
            "active" => $"Found **{sortedCurrent.Count}** active server(s). Full list attached.",
            "left" => $"Found **{leftEntries.Count}** left server(s) with saved data. Full list attached.",
            _ => $"Found **{sortedCurrent.Count}** active server(s) and **{leftEntries.Count}** left server(s) with saved data. Full list attached."
        };
        return (summaryMsg, plain.ToString());
    }

    public static byte[] BuildExportZip(GuildDataExport export)
    {
        var entries = BuildExportEntries(export);
        return PackZip(entries);
    }

    public static IReadOnlyList<ExportZipPart> BuildExportZips(
        GuildDataExport export, int maxBytes = DefaultMaxDmAttachmentBytes)
    {
        var timestamp = export.ExportedAt.ToDateTimeUtc().ToString("yyyyMMdd-HHmmss");
        var allEntries = BuildExportEntries(export);
        var single = PackZip(allEntries);
        if (single.Length <= maxBytes)
            return new[] { new ExportZipPart($"server-{export.GuildId}-{timestamp}.zip", single) };

        // Split entries across multiple ZIP archives while keeping each part within maxBytes.
        // If any single large array entry (e.g. messages/command_messages) exceeds maxBytes on its own,
        // split that array into numbered chunk files (e.g. command_messages_part1.json).
        var splittable = ExpandOversizedEntries(allEntries, maxBytes);
        var batches = new List<List<(string Name, byte[] Content)>>();
        var current = new List<(string Name, byte[] Content)>();

        foreach (var entry in splittable)
        {
            var candidate = new List<(string Name, byte[] Content)>(current) { entry };
            if (current.Count > 0 && PackZip(candidate).Length > maxBytes)
            {
                batches.Add(current);
                current = new List<(string Name, byte[] Content)> { entry };
            }
            else
            {
                current = candidate;
            }

            if (PackZip(current).Length > maxBytes)
                throw new PKError($"Export entry `{entry.Name}` exceeds Discord's DM attachment size limit.");
        }

        if (current.Count > 0)
            batches.Add(current);

        if (batches.Count == 1)
            return new[] { new ExportZipPart($"server-{export.GuildId}-{timestamp}.zip", PackZip(batches[0])) };

        return batches
            .Select((batch, idx) => new ExportZipPart(
                $"server-{export.GuildId}-{timestamp}-part{idx + 1}-of-{batches.Count}.zip",
                PackZip(batch)))
            .ToArray();
    }

    private static List<(string Name, byte[] Content)> BuildExportEntries(GuildDataExport export)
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

        var messagesJson = new JArray(export.Messages.Select(row => new JObject
        {
            ["mid"] = row.Mid.ToString(),
            ["guild"] = row.Guild?.ToString(),
            ["channel"] = row.Channel.ToString(),
            ["member"] = row.Member?.Value,
            ["sender"] = row.Sender.ToString(),
            ["original_mid"] = row.OriginalMid?.ToString(),
        }));

        var commandMessagesJson = new JArray(export.CommandMessages.Select(row => new JObject
        {
            ["mid"] = row.Mid.ToString(),
            ["guild"] = row.Guild.ToString(),
            ["channel"] = row.Channel.ToString(),
            ["sender"] = row.Sender.ToString(),
            ["original_mid"] = row.OriginalMid.ToString(),
        }));

        return new List<(string Name, byte[] Content)>
        {
            ("manifest.json", EncodeJson(manifest)),
            ("server.json", EncodeJson(serverJson)),
            ("system_guild.json", EncodeJson(systemGuildJson)),
            ("member_guild.json", EncodeJson(memberGuildJson)),
            ("autoproxy.json", EncodeJson(autoproxyJson)),
            ("messages.json", EncodeJson(messagesJson)),
            ("command_messages.json", EncodeJson(commandMessagesJson)),
        };
    }

    private static List<(string Name, byte[] Content)> ExpandOversizedEntries(
        List<(string Name, byte[] Content)> entries, int maxBytes)
    {
        var result = new List<(string Name, byte[] Content)>();
        foreach (var entry in entries)
        {
            if (PackZip(new[] { entry }).Length <= maxBytes)
            {
                result.Add(entry);
                continue;
            }

            var parsed = JToken.Parse(Encoding.UTF8.GetString(entry.Content));
            if (parsed is not JArray arr || arr.Count <= 1)
                throw new PKError($"Export entry `{entry.Name}` exceeds Discord's DM attachment size limit.");

            var stem = Path.GetFileNameWithoutExtension(entry.Name);
            var ext = Path.GetExtension(entry.Name);
            var chunks = SplitJsonArray(arr, stem, ext, maxBytes);
            result.AddRange(chunks);
        }

        return result;
    }

    private static List<(string Name, byte[] Content)> SplitJsonArray(
        JArray array, string stem, string ext, int maxBytes)
    {
        var parts = new List<(string Name, byte[] Content)>();
        var index = 0;
        var chunkNum = 1;

        while (index < array.Count)
        {
            var lo = 1;
            var hi = array.Count - index;
            var best = 0;
            byte[]? bestBytes = null;

            while (lo <= hi)
            {
                var mid = lo + (hi - lo) / 2;
                var slice = new JArray(array.Skip(index).Take(mid));
                var encoded = EncodeJson(slice);
                var name = $"{stem}_part{chunkNum}{ext}";
                if (PackZip(new[] { (name, encoded) }).Length <= maxBytes)
                {
                    best = mid;
                    bestBytes = encoded;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            if (best == 0 || bestBytes == null)
                throw new PKError($"Export entry `{stem}{ext}` exceeds Discord's DM attachment size limit.");

            parts.Add(($"{stem}_part{chunkNum}{ext}", bestBytes));
            index += best;
            chunkNum++;
        }

        return parts;
    }

    private static byte[] EncodeJson(JToken payload) =>
        Encoding.UTF8.GetBytes(payload.ToString(Formatting.Indented));

    private static byte[] PackZip(IEnumerable<(string Name, byte[] Content)> entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
                using var stream = entry.Open();
                stream.Write(content, 0, content.Length);
            }
        }

        return ms.ToArray();
    }

    private static MessageComponent[] BuildConfirmationButtons(
        string confirmLabel, string confirmCustomId, ButtonStyle confirmStyle, ulong ownerId) =>
        new[]
        {
            new MessageComponent
            {
                Type = ComponentType.ActionRow,
                Components = new[]
                {
                    new MessageComponent
                    {
                        Type = ComponentType.Button,
                        Style = confirmStyle,
                        Label = confirmLabel,
                        CustomId = confirmCustomId,
                    },
                    new MessageComponent
                    {
                        Type = ComponentType.Button,
                        Style = ButtonStyle.Secondary,
                        Label = "Cancel",
                        CustomId = $"{CancelConfirmPrefix}{ownerId}",
                    },
                },
            },
        };

    private static bool IsExpired(ulong messageId)
    {
        if (messageId == 0)
            return false;

        var created = DiscordUtils.SnowflakeToInstant(messageId);
        return SystemClock.Instance.GetCurrentInstant() - created > ConfirmationTimeout;
    }

    private static ulong ParseSingleOwnerId(string customId, string prefix)
    {
        var raw = customId[prefix.Length..];
        if (!ulong.TryParse(raw, out var ownerId) || ownerId == 0)
            throw new PKError("Invalid confirmation button payload.");
        return ownerId;
    }

    public static string EscapeMarkdown(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch is '\\' or '*' or '_' or '`' or '~' or '|' or '>')
                sb.Append('\\');
            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static string FormatServerLabel(ulong serverId, string? liveName, string? storedName)
    {
        if (!string.IsNullOrWhiteSpace(liveName))
            return $"**{EscapeMarkdown(liveName)}** (`{serverId}`)";

        var name = !string.IsNullOrWhiteSpace(storedName)
            ? $"**{EscapeMarkdown(storedName)}**"
            : "*Unknown server*";
        return $"{name} (`{serverId}`) [left]";
    }

    public static ulong ParseServerId(ApplicationCommandInteractionDataOption[]? options, string optionName)
    {
        var raw = GetOptionalStringOption(options, optionName);
        if (!BotConfig.TryParseSnowflake(raw, out var id))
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

    private static bool GetOptionalBoolOption(ApplicationCommandInteractionDataOption[]? options, string optionName)
    {
        var option = options?.FirstOrDefault(o => string.Equals(o.Name, optionName, StringComparison.OrdinalIgnoreCase));
        if (option == null)
            return false;

        return option.Value switch
        {
            bool b => b,
            JsonElement e when e.ValueKind == JsonValueKind.True => true,
            JsonElement e when e.ValueKind == JsonValueKind.False => false,
            string s when bool.TryParse(s, out var parsed) => parsed,
            _ => false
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

public record ExportZipPart(string Filename, byte[] Data);