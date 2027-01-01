using System.IO.Compression;
using System.Text.Json;

using Myriad.Serialization;
using Myriad.Types;

using Newtonsoft.Json.Linq;

using NodaTime;

using PluralKit.Bot;
using PluralKit.Core;

using Xunit;

namespace PluralKit.Tests;

public class AdminCommandTests
{
    [Fact]
    public void ParsesSingleAndMultipleOwnerIds()
    {
        Assert.Equal(
            new HashSet<ulong> { 123456789012345678UL },
            BotConfig.ParseOwnerIds("123456789012345678"));

        Assert.Equal(
            new HashSet<ulong> { 111111111111111111UL, 222222222222222222UL, 333333333333333333UL },
            BotConfig.ParseOwnerIds("111111111111111111, 222222222222222222;333333333333333333\n111111111111111111"));
    }

    [Fact]
    public void IgnoresBlankZeroAndInvalidOwnerIds()
    {
        Assert.Empty(BotConfig.ParseOwnerIds(null));
        Assert.Empty(BotConfig.ParseOwnerIds("   "));
        Assert.Equal(
            new HashSet<ulong> { 424242424242424242UL },
            BotConfig.ParseOwnerIds("0, not-an-id, -5, 424242424242424242, "));

        var config = new BotConfig { OwnerIds = "111, 222" };
        Assert.Equal(new HashSet<ulong> { 111UL, 222UL }, config.GetOwnerIds());
    }

    [Fact]
    public void ParsesAndValidatesServerIdOptions()
    {
        var validOptions = new[]
        {
            new ApplicationCommandInteractionDataOption { Name = "server_id", Value = " 987654321098765432 " },
        };
        Assert.Equal(987654321098765432UL, ApplicationCommandAdmin.ParseServerId(validOptions, "server_id"));

        foreach (var bad in new[] { "", "0", "not-a-snowflake", "-10", "999999999999999999999999" })
        {
            var badOptions = new[]
            {
                new ApplicationCommandInteractionDataOption { Name = "server_id", Value = bad },
            };
            Assert.Throws<PKError>(() => ApplicationCommandAdmin.ParseServerId(badOptions, "server_id"));
        }

        Assert.Throws<PKError>(() => ApplicationCommandAdmin.ParseServerId(null, "server_id"));
    }

    [Fact]
    public void AdminCommandSerializesAsBotDmOnlyWithValidSubcommands()
    {
        var opts = new JsonSerializerOptions().ConfigureForMyriad();
        var requests = ApplicationCommandTree.BuildGlobalCommandRequests();
        var adminRequest = Assert.Single(requests, r => r.Name == "admin");
        var sayRequest = Assert.Single(requests, r => r.Name == "s");

        var adminJson = JsonDocument.Parse(JsonSerializer.Serialize(adminRequest, opts)).RootElement;
        var sayJson = JsonDocument.Parse(JsonSerializer.Serialize(sayRequest, opts)).RootElement;

        // /admin must be restricted to BOT_DM (1), while /s omits contexts
        var contexts = adminJson.GetProperty("contexts").EnumerateArray().Select(e => e.GetInt32()).ToArray();
        Assert.Equal(new[] { 1 }, contexts);
        Assert.False(sayJson.TryGetProperty("contexts", out _));

        var subcommands = adminJson.GetProperty("options").EnumerateArray().ToDictionary(e => e.GetProperty("name").GetString()!);
        Assert.Equal(new[] { "export", "leave", "servers", "transfer" }, subcommands.Keys.OrderBy(k => k).ToArray());

        // Discord rejects `required`, `autocomplete`, and `default` on SUB_COMMAND (type 1) options
        foreach (var sub in subcommands.Values)
        {
            Assert.Equal(1, sub.GetProperty("type").GetInt32());
            Assert.False(sub.TryGetProperty("required", out _));
            Assert.False(sub.TryGetProperty("autocomplete", out _));
            Assert.False(sub.TryGetProperty("default", out _));
        }

        // Subcommand parameters should use STRING (type 3) with required: true for 64-bit snowflakes
        var transferOpts = subcommands["transfer"].GetProperty("options").EnumerateArray().ToArray();
        Assert.Equal(2, transferOpts.Length);
        Assert.All(transferOpts, opt =>
        {
            Assert.Equal(3, opt.GetProperty("type").GetInt32());
            Assert.True(opt.GetProperty("required").GetBoolean());
        });
    }

    [Fact]
    public void FormatsCurrentAndLeftServersWithSavedData()
    {
        var current = new[]
        {
            new PartialGuild { Id = 200UL, Name = "Zeta Guild" },
            new PartialGuild { Id = 100UL, Name = "Alpha Guild" },
        };
        var summaries = new Dictionary<ulong, GuildDataSummary>
        {
            [100UL] = new(100UL, 1, 0, 0, 0, 0, 5),
            [300UL] = new(300UL, 0, 2, 1, 0, 0, 0),
            [400UL] = new(400UL, 1, 0, 0, 0, 0, 0),
        };
        var knownNames = new Dictionary<ulong, string>
        {
            [300UL] = "Old Home",
        };

        var (content, attachment) = ApplicationCommandAdmin.FormatServerList(current, summaries, knownNames);

        Assert.Null(attachment);
        Assert.Contains("**Current servers (2)**", content);
        Assert.Contains("**Alpha Guild** (`100`) — 6 saved row(s): 1 server config, 5 command_messages", content);
        Assert.Contains("**Zeta Guild** (`200`) — no saved data", content);
        Assert.Contains("**Left servers with saved data (2)**", content);
        Assert.Contains("**Old Home** (`300`) — 3 saved row(s): 2 system_guild, 1 member_guild", content);
        Assert.Contains("*(unknown name)* (`400`) — 1 saved row(s): 1 server config", content);

        // Alpha Guild should appear before Zeta Guild; named left server before unknown left server
        Assert.True(content.IndexOf("Alpha Guild", StringComparison.Ordinal) < content.IndexOf("Zeta Guild", StringComparison.Ordinal));
        Assert.True(content.IndexOf("Old Home", StringComparison.Ordinal) < content.IndexOf("(unknown name)", StringComparison.Ordinal));
    }

    [Fact]
    public void AttachesPlainTextFileWhenServerListExceedsInlineLimit()
    {
        var current = Enumerable.Range(1, 20)
            .Select(i => new PartialGuild { Id = (ulong)(100000000000000000 + i), Name = $"Server Number {i:D2}" })
            .ToArray();
        var summaries = new Dictionary<ulong, GuildDataSummary>();
        var knownNames = new Dictionary<ulong, string>();

        var (content, attachment) = ApplicationCommandAdmin.FormatServerList(
            current, summaries, knownNames, maxInlineLength: 200);

        Assert.NotNull(attachment);
        Assert.Contains("Found **20** current server(s) and **0** left server(s) with saved data.", content);
        Assert.Contains("Server Number 01 (100000000000000001)", attachment);
        Assert.Contains("Server Number 20 (100000000000000020)", attachment);
    }

    [Fact]
    public void BuildsExportZipWithAllTablesAndStringSnowflakes()
    {
        const ulong guildId = 987654321098765432UL;
        const ulong channelId = 123456789012345678UL;
        const ulong senderId = 555555555555555555UL;
        const ulong messageId = 777777777777777777UL;
        const ulong originalMid = 777777777777777770UL;
        var exportedAt = Instant.FromUtc(2027, 1, 1, 12, 0, 0);

        var export = new GuildDataExport(
            guildId,
            "Exported Guild",
            exportedAt,
            new ServerConfigExportRow
            {
                Id = guildId,
                LogChannel = channelId,
                Blacklist = new[] { channelId },
                LogBlacklist = Array.Empty<ulong>(),
                LogCleanupEnabled = true,
                InvalidCommandResponseEnabled = false,
                RequireSystemTag = true,
                SuppressNotifications = true,
            },
            new[]
            {
                new SystemGuildExportRow
                {
                    System = new SystemId(10),
                    SystemHid = "abcde",
                    Guild = guildId,
                    ProxyEnabled = true,
                    Tag = "[SYS]",
                    TagEnabled = true,
                },
            },
            new[]
            {
                new MemberGuildExportRow
                {
                    Member = new MemberId(20),
                    MemberHid = "fghij",
                    System = new SystemId(10),
                    Guild = guildId,
                    DisplayName = "Server Nick",
                    KeepProxy = true,
                },
            },
            new[]
            {
                new AutoproxyExportRow
                {
                    System = new SystemId(10),
                    SystemHid = "abcde",
                    ChannelId = 0,
                    GuildId = guildId,
                    AutoproxyMode = AutoproxyMode.Latch,
                    AutoproxyMember = new MemberId(20),
                    AutoproxyMemberHid = "fghij",
                    LastLatchTimestamp = exportedAt,
                },
            },
            new[]
            {
                new PKMessage
                {
                    Mid = messageId,
                    Guild = guildId,
                    Channel = channelId,
                    Member = new MemberId(20),
                    Sender = senderId,
                    OriginalMid = originalMid,
                },
            },
            new[]
            {
                new PluralKit.Core.CommandMessage
                {
                    Mid = messageId + 1,
                    Guild = guildId,
                    Channel = channelId,
                    Sender = senderId,
                    OriginalMid = originalMid + 1,
                },
            });

        var zipBytes = ApplicationCommandAdmin.BuildExportZip(export);

        using var ms = new MemoryStream(zipBytes);
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read);

        var entryNames = archive.Entries.Select(e => e.FullName).OrderBy(n => n).ToArray();
        Assert.Equal(new[]
        {
            "autoproxy.json",
            "command_messages.json",
            "manifest.json",
            "member_guild.json",
            "messages.json",
            "server.json",
            "system_guild.json",
        }, entryNames);

        var manifest = ReadJson<JObject>(archive, "manifest.json");
        Assert.Equal(guildId.ToString(), manifest.Value<string>("server_id"));
        Assert.Equal("Exported Guild", manifest.Value<string>("server_name"));
        Assert.Equal(1, manifest["counts"]!.Value<int>("servers"));
        Assert.Equal(1, manifest["counts"]!.Value<int>("command_messages"));

        var server = ReadJson<JObject>(archive, "server.json");
        Assert.Equal(guildId.ToString(), server.Value<string>("id"));
        Assert.Equal(channelId.ToString(), server.Value<string>("log_channel"));
        Assert.True(server.Value<bool>("suppress_notifications"));

        var commandMessages = ReadJson<JArray>(archive, "command_messages.json");
        var cmdRow = Assert.Single(commandMessages);
        Assert.Equal((messageId + 1).ToString(), cmdRow.Value<string>("mid"));
        Assert.Equal(guildId.ToString(), cmdRow.Value<string>("guild"));
        Assert.Equal(senderId.ToString(), cmdRow.Value<string>("sender"));
    }

    private static T ReadJson<T>(ZipArchive archive, string entryName) where T : JToken
    {
        var entry = archive.GetEntry(entryName);
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry!.Open());
        return (T)JToken.Parse(reader.ReadToEnd());
    }
}