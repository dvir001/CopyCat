using Dapper;

using NodaTime;

namespace PluralKit.Core;

public partial class ModelRepository
{
    public Task UpsertKnownGuild(ulong guildId, string name)
    {
        if (guildId == 0 || string.IsNullOrWhiteSpace(name))
            return Task.CompletedTask;

        return _db.Execute(conn => conn.ExecuteAsync(
            "insert into known_guilds (id, name, updated_at) "
          + "values (@id, @name, now()) "
          + "on conflict (id) do update set name = excluded.name, updated_at = now()",
            new { id = guildId, name }));
    }

    public async Task UpsertKnownGuilds(IEnumerable<(ulong Id, string Name)> guilds)
    {
        var items = guilds
            .Where(g => g.Id != 0 && !string.IsNullOrWhiteSpace(g.Name))
            .GroupBy(g => g.Id)
            .Select(g => g.First())
            .ToArray();

        if (items.Length == 0)
            return;

        var ids = items.Select(g => (long)g.Id).ToArray();
        var names = items.Select(g => g.Name).ToArray();

        await _db.Execute(conn => conn.ExecuteAsync(
            "insert into known_guilds (id, name, updated_at) "
          + "select id, name, now() from unnest(@ids, @names) as t(id, name) "
          + "on conflict (id) do update set name = excluded.name, updated_at = now()",
            new { ids, names }));
    }

    public async Task<Dictionary<ulong, string>> GetKnownGuildNames(IEnumerable<ulong> guildIds)
    {
        var ids = guildIds.Where(id => id != 0).Distinct().Select(id => (long)id).ToArray();
        if (ids.Length == 0)
            return new Dictionary<ulong, string>();

        await using var conn = await _db.Obtain();
        var rows = await conn.QueryAsync<KnownGuildRow>(
            "select id, name from known_guilds where id = any(@ids)",
            new { ids });

        return rows.ToDictionary(r => r.Id, r => r.Name);
    }

    public async Task<Dictionary<ulong, GuildDataSummary>> GetAllGuildDataSummaries()
    {
        var counts = new Dictionary<ulong, MutableGuildCounts>();

        await using (var conn = await _db.Obtain())
        {
            var mainRows = await conn.QueryAsync<GuildCountRow>(
                "select 'servers' as source, id as guild_id, 1 as count from servers where id <> 0 "
              + "union all "
              + "select 'system_guild' as source, guild as guild_id, count(*)::int as count from system_guild where guild <> 0 group by guild "
              + "union all "
              + "select 'member_guild' as source, guild as guild_id, count(*)::int as count from member_guild where guild <> 0 group by guild "
              + "union all "
              + "select 'autoproxy' as source, guild_id, count(*)::int as count from autoproxy where guild_id <> 0 group by guild_id");

            ApplyCountRows(counts, mainRows);
        }

        await using (var msgConn = await _db.Obtain(messages: true))
        {
            var msgRows = await msgConn.QueryAsync<GuildCountRow>(
                "select 'messages' as source, guild as guild_id, count(*)::int as count from messages where guild is not null and guild <> 0 group by guild "
              + "union all "
              + "select 'command_messages' as source, guild as guild_id, count(*)::int as count from command_messages where guild <> 0 group by guild");

            ApplyCountRows(counts, msgRows);
        }

        return counts.ToDictionary(
            kv => kv.Key,
            kv => new GuildDataSummary(
                kv.Key,
                kv.Value.Servers,
                kv.Value.SystemGuild,
                kv.Value.MemberGuild,
                kv.Value.Autoproxy,
                kv.Value.Messages,
                kv.Value.CommandMessages));
    }

    public async Task<GuildDataSummary> GetGuildDataSummary(ulong guildId)
    {
        var counts = new MutableGuildCounts();

        await using (var conn = await _db.Obtain())
        {
            var mainRows = await conn.QueryAsync<GuildCountRow>(
                "select 'servers' as source, @guildId::bigint as guild_id, count(*)::int as count from servers where id = @guildId "
              + "union all "
              + "select 'system_guild' as source, @guildId::bigint as guild_id, count(*)::int as count from system_guild where guild = @guildId "
              + "union all "
              + "select 'member_guild' as source, @guildId::bigint as guild_id, count(*)::int as count from member_guild where guild = @guildId "
              + "union all "
              + "select 'autoproxy' as source, @guildId::bigint as guild_id, count(*)::int as count from autoproxy where guild_id = @guildId",
                new { guildId });

            foreach (var row in mainRows)
                ApplySingleCountRow(counts, row);
        }

        await using (var msgConn = await _db.Obtain(messages: true))
        {
            var msgRows = await msgConn.QueryAsync<GuildCountRow>(
                "select 'messages' as source, @guildId::bigint as guild_id, count(*)::int as count from messages where guild = @guildId "
              + "union all "
              + "select 'command_messages' as source, @guildId::bigint as guild_id, count(*)::int as count from command_messages where guild = @guildId",
                new { guildId });

            foreach (var row in msgRows)
                ApplySingleCountRow(counts, row);
        }

        return new GuildDataSummary(
            guildId,
            counts.Servers,
            counts.SystemGuild,
            counts.MemberGuild,
            counts.Autoproxy,
            counts.Messages,
            counts.CommandMessages);
    }

    public async Task<GuildDataTransferResult> TransferGuildData(ulong fromGuildId, ulong toGuildId)
    {
        if (fromGuildId == 0 || toGuildId == 0)
            throw new ArgumentException("Guild IDs must be non-zero.");
        if (fromGuildId == toGuildId)
            throw new ArgumentException("Source and target guild IDs must be different.");

        int serversMoved;
        int systemGuildMoved;
        int memberGuildMoved;
        int autoproxyMoved;
        int messagesMoved;
        int commandMessagesMoved;

        var args = new { fromGuild = fromGuildId, toGuild = toGuildId };

        await using (var conn = await _db.Obtain())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            try
            {
                await conn.ExecuteAsync(
                    "insert into servers ("
                  + "    id, log_channel, log_blacklist, blacklist,"
                  + "    log_cleanup_enabled, invalid_command_response_enabled,"
                  + "    require_system_tag, suppress_notifications"
                  + ") "
                  + "select "
                  + "    @toGuild, log_channel, log_blacklist, blacklist,"
                  + "    log_cleanup_enabled, invalid_command_response_enabled,"
                  + "    require_system_tag, suppress_notifications "
                  + "from servers where id = @fromGuild "
                  + "on conflict (id) do update set "
                  + "    log_channel = excluded.log_channel,"
                  + "    log_blacklist = excluded.log_blacklist,"
                  + "    blacklist = excluded.blacklist,"
                  + "    log_cleanup_enabled = excluded.log_cleanup_enabled,"
                  + "    invalid_command_response_enabled = excluded.invalid_command_response_enabled,"
                  + "    require_system_tag = excluded.require_system_tag,"
                  + "    suppress_notifications = excluded.suppress_notifications",
                    args, tx);
                serversMoved = await conn.ExecuteAsync("delete from servers where id = @fromGuild", args, tx);

                await conn.ExecuteAsync(
                    "insert into system_guild ("
                  + "    system, guild, proxy_enabled, tag, tag_enabled,"
                  + "    avatar_url, display_name, name_format"
                  + ") "
                  + "select "
                  + "    system, @toGuild, proxy_enabled, tag, tag_enabled,"
                  + "    avatar_url, display_name, name_format "
                  + "from system_guild where guild = @fromGuild "
                  + "on conflict (system, guild) do update set "
                  + "    proxy_enabled = excluded.proxy_enabled,"
                  + "    tag = excluded.tag,"
                  + "    tag_enabled = excluded.tag_enabled,"
                  + "    avatar_url = excluded.avatar_url,"
                  + "    display_name = excluded.display_name,"
                  + "    name_format = excluded.name_format",
                    args, tx);
                systemGuildMoved = await conn.ExecuteAsync("delete from system_guild where guild = @fromGuild", args, tx);

                await conn.ExecuteAsync(
                    "insert into member_guild (member, guild, display_name, avatar_url, keep_proxy) "
                  + "select member, @toGuild, display_name, avatar_url, keep_proxy "
                  + "from member_guild where guild = @fromGuild "
                  + "on conflict (member, guild) do update set "
                  + "    display_name = excluded.display_name,"
                  + "    avatar_url = excluded.avatar_url,"
                  + "    keep_proxy = excluded.keep_proxy",
                    args, tx);
                memberGuildMoved = await conn.ExecuteAsync("delete from member_guild where guild = @fromGuild", args, tx);

                await conn.ExecuteAsync(
                    "insert into autoproxy ("
                  + "    system, channel_id, guild_id, autoproxy_mode,"
                  + "    autoproxy_member, last_latch_timestamp"
                  + ") "
                  + "select "
                  + "    system, channel_id, @toGuild, autoproxy_mode,"
                  + "    autoproxy_member, last_latch_timestamp "
                  + "from autoproxy where guild_id = @fromGuild "
                  + "on conflict (system, channel_id, guild_id) do update set "
                  + "    autoproxy_mode = excluded.autoproxy_mode,"
                  + "    autoproxy_member = excluded.autoproxy_member,"
                  + "    last_latch_timestamp = excluded.last_latch_timestamp",
                    args, tx);
                autoproxyMoved = await conn.ExecuteAsync("delete from autoproxy where guild_id = @fromGuild", args, tx);

                if (!_db.HasSeparateMessagesDatabase)
                {
                    messagesMoved = await conn.ExecuteAsync(
                        "update messages set guild = @toGuild where guild = @fromGuild", args, tx);
                    commandMessagesMoved = await conn.ExecuteAsync(
                        "update command_messages set guild = @toGuild where guild = @fromGuild", args, tx);
                }
                else
                {
                    messagesMoved = 0;
                    commandMessagesMoved = 0;
                }

                await tx.CommitAsync();
            }
            catch
            {
                await tx.RollbackAsync();
                throw;
            }
        }

        if (_db.HasSeparateMessagesDatabase)
        {
            await using var msgConn = await _db.Obtain(messages: true);
            await using var msgTx = await msgConn.BeginTransactionAsync();
            try
            {
                messagesMoved = await msgConn.ExecuteAsync(
                    "update messages set guild = @toGuild where guild = @fromGuild", args, msgTx);
                commandMessagesMoved = await msgConn.ExecuteAsync(
                    "update command_messages set guild = @toGuild where guild = @fromGuild", args, msgTx);
                await msgTx.CommitAsync();
            }
            catch
            {
                await msgTx.RollbackAsync();
                throw;
            }
        }

        var result = new GuildDataTransferResult(
            fromGuildId,
            toGuildId,
            serversMoved,
            systemGuildMoved,
            memberGuildMoved,
            autoproxyMoved,
            messagesMoved,
            commandMessagesMoved);

        _logger.Information(
            "Transferred guild data from {FromGuildId} to {ToGuildId}: {@TransferResult}",
            fromGuildId, toGuildId, result);

        return result;
    }

    public async Task<GuildDataExport> ExportGuildData(ulong guildId, string? guildName = null)
    {
        ServerConfigExportRow? serverConfig;
        List<SystemGuildExportRow> systemGuild;
        List<MemberGuildExportRow> memberGuild;
        List<AutoproxyExportRow> autoproxy;
        List<PKMessage> messages;
        List<CommandMessage> commandMessages;

        await using (var conn = await _db.Obtain())
        {
            serverConfig = await conn.QueryFirstOrDefaultAsync<ServerConfigExportRow>(
                "select id, log_channel, log_blacklist, blacklist,"
              + " log_cleanup_enabled, invalid_command_response_enabled,"
              + " require_system_tag, suppress_notifications "
              + "from servers where id = @guildId",
                new { guildId });

            systemGuild = (await conn.QueryAsync<SystemGuildExportRow>(
                "select sg.system, trim(s.hid) as system_hid, sg.guild, sg.proxy_enabled, sg.tag, sg.tag_enabled,"
              + " sg.avatar_url, sg.display_name, sg.name_format "
              + "from system_guild sg "
              + "left join systems s on s.id = sg.system "
              + "where sg.guild = @guildId "
              + "order by sg.system",
                new { guildId })).ToList();

            memberGuild = (await conn.QueryAsync<MemberGuildExportRow>(
                "select mg.member, trim(m.hid) as member_hid, m.system, mg.guild,"
              + " mg.display_name, mg.avatar_url, mg.keep_proxy "
              + "from member_guild mg "
              + "left join members m on m.id = mg.member "
              + "where mg.guild = @guildId "
              + "order by mg.member",
                new { guildId })).ToList();

            autoproxy = (await conn.QueryAsync<AutoproxyExportRow>(
                "select a.system, trim(s.hid) as system_hid, a.channel_id, a.guild_id,"
              + " a.autoproxy_mode, a.autoproxy_member, trim(m.hid) as autoproxy_member_hid,"
              + " a.last_latch_timestamp "
              + "from autoproxy a "
              + "left join systems s on s.id = a.system "
              + "left join members m on m.id = a.autoproxy_member "
              + "where a.guild_id = @guildId "
              + "order by a.system, a.channel_id",
                new { guildId })).ToList();
        }

        await using (var msgConn = await _db.Obtain(messages: true))
        {
            messages = (await msgConn.QueryAsync<PKMessage>(
                "select mid, guild, channel, member, sender, original_mid "
              + "from messages where guild = @guildId order by mid",
                new { guildId })).ToList();

            commandMessages = (await msgConn.QueryAsync<CommandMessage>(
                "select mid, guild, channel, sender, original_mid "
              + "from command_messages where guild = @guildId order by mid",
                new { guildId })).ToList();
        }

        return new GuildDataExport(
            guildId,
            guildName,
            SystemClock.Instance.GetCurrentInstant(),
            serverConfig,
            systemGuild,
            memberGuild,
            autoproxy,
            messages,
            commandMessages);
    }

    private static void ApplyCountRows(Dictionary<ulong, MutableGuildCounts> target, IEnumerable<GuildCountRow> rows)
    {
        foreach (var row in rows)
        {
            if (row.GuildId == 0 || row.Count <= 0)
                continue;

            if (!target.TryGetValue(row.GuildId, out var counts))
            {
                counts = new MutableGuildCounts();
                target[row.GuildId] = counts;
            }

            ApplySingleCountRow(counts, row);
        }
    }

    private static void ApplySingleCountRow(MutableGuildCounts counts, GuildCountRow row)
    {
        switch (row.Source)
        {
            case "servers":
                counts.Servers = row.Count;
                break;
            case "system_guild":
                counts.SystemGuild = row.Count;
                break;
            case "member_guild":
                counts.MemberGuild = row.Count;
                break;
            case "autoproxy":
                counts.Autoproxy = row.Count;
                break;
            case "messages":
                counts.Messages = row.Count;
                break;
            case "command_messages":
                counts.CommandMessages = row.Count;
                break;
        }
    }

    private class KnownGuildRow
    {
        public ulong Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private class GuildCountRow
    {
        public string Source { get; set; } = string.Empty;
        public ulong GuildId { get; set; }
        public int Count { get; set; }
    }

    private class MutableGuildCounts
    {
        public int Servers { get; set; }
        public int SystemGuild { get; set; }
        public int MemberGuild { get; set; }
        public int Autoproxy { get; set; }
        public int Messages { get; set; }
        public int CommandMessages { get; set; }
    }
}

public record GuildDataSummary(
    ulong GuildId,
    int ServerConfigCount,
    int SystemGuildCount,
    int MemberGuildCount,
    int AutoproxyCount,
    int MessageCount,
    int CommandMessageCount)
{
    public int TotalRows =>
        ServerConfigCount + SystemGuildCount + MemberGuildCount + AutoproxyCount + MessageCount + CommandMessageCount;
}

public record GuildDataTransferResult(
    ulong FromGuildId,
    ulong ToGuildId,
    int ServerConfigMoved,
    int SystemGuildMoved,
    int MemberGuildMoved,
    int AutoproxyMoved,
    int MessagesMoved,
    int CommandMessagesMoved)
{
    public int TotalMoved =>
        ServerConfigMoved + SystemGuildMoved + MemberGuildMoved + AutoproxyMoved + MessagesMoved + CommandMessagesMoved;
}

public class ServerConfigExportRow
{
    public ulong Id { get; set; }
    public ulong? LogChannel { get; set; }
    public ulong[] LogBlacklist { get; set; } = Array.Empty<ulong>();
    public ulong[] Blacklist { get; set; } = Array.Empty<ulong>();
    public bool LogCleanupEnabled { get; set; }
    public bool InvalidCommandResponseEnabled { get; set; }
    public bool RequireSystemTag { get; set; }
    public bool SuppressNotifications { get; set; }
}

public class SystemGuildExportRow
{
    public SystemId System { get; set; }
    public string? SystemHid { get; set; }
    public ulong Guild { get; set; }
    public bool ProxyEnabled { get; set; }
    public string? Tag { get; set; }
    public bool TagEnabled { get; set; }
    public string? AvatarUrl { get; set; }
    public string? DisplayName { get; set; }
    public string? NameFormat { get; set; }
}

public class MemberGuildExportRow
{
    public MemberId Member { get; set; }
    public string? MemberHid { get; set; }
    public SystemId? System { get; set; }
    public ulong Guild { get; set; }
    public string? DisplayName { get; set; }
    public string? AvatarUrl { get; set; }
    public bool? KeepProxy { get; set; }
}

public class AutoproxyExportRow
{
    public SystemId System { get; set; }
    public string? SystemHid { get; set; }
    public ulong ChannelId { get; set; }
    public ulong GuildId { get; set; }
    public AutoproxyMode AutoproxyMode { get; set; }
    public MemberId? AutoproxyMember { get; set; }
    public string? AutoproxyMemberHid { get; set; }
    public Instant? LastLatchTimestamp { get; set; }
}

public record GuildDataExport(
    ulong GuildId,
    string? GuildName,
    Instant ExportedAt,
    ServerConfigExportRow? ServerConfig,
    IReadOnlyList<SystemGuildExportRow> SystemGuild,
    IReadOnlyList<MemberGuildExportRow> MemberGuild,
    IReadOnlyList<AutoproxyExportRow> Autoproxy,
    IReadOnlyList<PKMessage> Messages,
    IReadOnlyList<CommandMessage> CommandMessages)
{
    public int TotalRows =>
        (ServerConfig != null ? 1 : 0)
        + SystemGuild.Count
        + MemberGuild.Count
        + Autoproxy.Count
        + Messages.Count
        + CommandMessages.Count;
}