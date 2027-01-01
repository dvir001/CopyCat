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
        Assert.Empty(BotConfig.ParseOwnerIds(null));
        Assert.Empty(BotConfig.ParseOwnerIds("   "));

        Assert.Equal(
            new HashSet<ulong> { 123456789012345678UL },
            BotConfig.ParseOwnerIds("123456789012345678"));

        Assert.Equal(
            new HashSet<ulong> { 111111111111111111UL, 222222222222222222UL },
            BotConfig.ParseOwnerIds(" 111111111111111111, 222222222222222222 , 111111111111111111, "));

        var config = new BotConfig { OwnerIds = "111111111111111111, 222222222222222222" };
        Assert.Equal(new HashSet<ulong> { 111111111111111111UL, 222222222222222222UL }, config.GetOwnerIds());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("12345")]
    [InlineData("not-an-id")]
    [InlineData("-5")]
    [InlineData("111111111111111111 222222222222222222")]
    [InlineData("9223372036854775808")]
    public void RejectsInvalidOwnerIdsFailFast(string invalid)
    {
        Assert.Throws<FormatException>(() => BotConfig.ParseOwnerIds(invalid));
    }

    [Fact]
    public void ParsesAndValidatesServerIdOptions()
    {
        var validOptions = new[]
        {
            new ApplicationCommandInteractionDataOption { Name = "server", Value = " 987654321098765432 " },
        };
        Assert.Equal(987654321098765432UL, ApplicationCommandAdmin.ParseServerId(validOptions, "server"));

        foreach (var bad in new[] { "", "0", "123", "not-a-snowflake", "-10", "9223372036854775808" })
        {
            var badOptions = new[]
            {
                new ApplicationCommandInteractionDataOption { Name = "server", Value = bad },
            };
            Assert.Throws<PKError>(() => ApplicationCommandAdmin.ParseServerId(badOptions, "server"));
        }

        Assert.Throws<PKError>(() => ApplicationCommandAdmin.ParseServerId(null, "server"));
    }

    [Fact]
    public void AdminCommandSerializesAsBotDmOnlyGuildInstallWithUnifiedSubcommands()
    {
        var opts = new JsonSerializerOptions().ConfigureForMyriad();
        var requests = ApplicationCommandTree.BuildGlobalCommandRequests();
        var adminRequest = Assert.Single(requests, r => r.Name == "admin");
        var sayRequest = Assert.Single(requests, r => r.Name == "s");

        var adminJson = JsonDocument.Parse(JsonSerializer.Serialize(adminRequest, opts)).RootElement;
        var sayJson = JsonDocument.Parse(JsonSerializer.Serialize(sayRequest, opts)).RootElement;

        // /admin must be restricted to BOT_DM (1) + GUILD_INSTALL (0), while /s omits both
        var contexts = adminJson.GetProperty("contexts").EnumerateArray().Select(e => e.GetInt32()).ToArray();
        var installTypes = adminJson.GetProperty("integration_types").EnumerateArray().Select(e => e.GetInt32()).ToArray();
        Assert.Equal(new[] { 1 }, contexts);
        Assert.Equal(new[] { 0 }, installTypes);
        Assert.False(sayJson.TryGetProperty("contexts", out _));
        Assert.False(sayJson.TryGetProperty("integration_types", out _));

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

        // Verify unified option names, types, choices, and autocomplete flags
        var serversOpts = subcommands["servers"].GetProperty("options").EnumerateArray().ToDictionary(e => e.GetProperty("name").GetString()!);
        Assert.Equal(new[] { "status" }, serversOpts.Keys.ToArray());

        var transferOpts = subcommands["transfer"].GetProperty("options").EnumerateArray().ToDictionary(e => e.GetProperty("name").GetString()!);
        Assert.Equal(new[] { "on_conflict", "source_server", "target_server" }, transferOpts.Keys.OrderBy(k => k).ToArray());
        Assert.True(transferOpts["source_server"].GetProperty("required").GetBoolean());
        Assert.True(transferOpts["source_server"].GetProperty("autocomplete").GetBoolean());
        Assert.True(transferOpts["target_server"].GetProperty("required").GetBoolean());
        Assert.True(transferOpts["target_server"].GetProperty("autocomplete").GetBoolean());
        Assert.False(transferOpts["on_conflict"].TryGetProperty("required", out _));

        var exportOpts = subcommands["export"].GetProperty("options").EnumerateArray().ToDictionary(e => e.GetProperty("name").GetString()!);
        Assert.Equal(new[] { "server" }, exportOpts.Keys.ToArray());
        Assert.True(exportOpts["server"].GetProperty("autocomplete").GetBoolean());

        var leaveOpts = subcommands["leave"].GetProperty("options").EnumerateArray().ToDictionary(e => e.GetProperty("name").GetString()!);
        Assert.Equal(new[] { "delete_data", "server" }, leaveOpts.Keys.OrderBy(k => k).ToArray());
        Assert.True(leaveOpts["server"].GetProperty("autocomplete").GetBoolean());
        Assert.Equal(5, leaveOpts["delete_data"].GetProperty("type").GetInt32()); // Boolean
    }

    [Fact]
    public void FormatsCurrentAndLeftServersWithStatusFilterAndMarkdownEscaping()
    {
        var current = new[]
        {
            new PartialGuild { Id = 200000000000000000UL, Name = "Zeta Guild" },
            new PartialGuild { Id = 100000000000000000UL, Name = "Alpha *Guild*" },
        };
        var summaries = new Dictionary<ulong, GuildDataSummary>
        {
            [100000000000000000UL] = new(100000000000000000UL, 1, 0, 0, 0, 0, 5),
            [300000000000000000UL] = new(300000000000000000UL, 0, 2, 1, 0, 0, 0),
            [400000000000000000UL] = new(400000000000000000UL, 1, 0, 0, 0, 0, 0),
        };
        var knownNames = new Dictionary<ulong, string>
        {
            [300000000000000000UL] = "Old_Home",
        };

        var (content, attachment) = ApplicationCommandAdmin.FormatServerList(current, summaries, knownNames);

        Assert.Null(attachment);
        Assert.Contains("**Active servers (2)**", content);
        Assert.Contains("**Alpha \\*Guild\\*** (`100000000000000000`) — 6 saved row(s): 1 server config, 5 command_messages", content);
        Assert.Contains("**Zeta Guild** (`200000000000000000`) — no saved data", content);
        Assert.Contains("**Left servers with saved data (2)**", content);
        Assert.Contains("**Old\\_Home** (`300000000000000000`) [left] — 3 saved row(s): 2 system_guild, 1 member_guild", content);
        Assert.Contains("*Unknown server* (`400000000000000000`) [left] — 1 saved row(s): 1 server config", content);

        // Status filter: active only / left only
        var (activeOnly, _) = ApplicationCommandAdmin.FormatServerList(current, summaries, knownNames, status: "active");
        Assert.Contains("**Active servers (2)**", activeOnly);
        Assert.DoesNotContain("Left servers with saved data", activeOnly);

        var (leftOnly, _) = ApplicationCommandAdmin.FormatServerList(current, summaries, knownNames, status: "left");
        Assert.Contains("**Left servers with saved data (2)**", leftOnly);
        Assert.DoesNotContain("Active servers", leftOnly);
    }

    [Fact]
    public void BuildsAutocompleteChoicesForActiveAndDataServers()
    {
        var current = new[]
        {
            new PartialGuild { Id = 600000000000000001UL, Name = "Alpha Guild" },
            new PartialGuild { Id = 600000000000000002UL, Name = "Gamma Guild" },
        };
        var summaries = new Dictionary<ulong, GuildDataSummary>
        {
            [600000000000000001UL] = new(600000000000000001UL, 1, 0, 0, 0, 0, 3),
            [600000000000000003UL] = new(600000000000000003UL, 0, 0, 0, 0, 0, 12),
        };
        var knownNames = new Dictionary<ulong, string>
        {
            [600000000000000003UL] = "Beta Left",
        };

        var activeChoices = ApplicationCommandAdmin.BuildActiveServerChoices(current, "alpha");
        var activeSingle = Assert.Single(activeChoices);
        Assert.Equal("600000000000000001", activeSingle.Value);
        Assert.Contains("Alpha Guild", activeSingle.Name);
        Assert.Empty(ApplicationCommandAdmin.BuildActiveServerChoices(current, "beta"));

        var dataChoices = ApplicationCommandAdmin.BuildDataServerChoices(current, summaries, knownNames, "beta");
        var dataSingle = Assert.Single(dataChoices);
        Assert.Equal("600000000000000003", dataSingle.Value);
        Assert.Contains("[left]", dataSingle.Name);
        Assert.Contains("12 rows", dataSingle.Name);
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
        Assert.Contains("Found **20** active server(s) and **0** left server(s) with saved data.", content);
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

    [Fact]
    public void SplitsLargeExportAcrossMultipleZipPartsUnderLimit()
    {
        const ulong guildId = 987654321098765432UL;
        var exportedAt = Instant.FromUtc(2027, 1, 1, 12, 0, 0);
        var commandMessages = Enumerable.Range(0, 80)
            .Select(i => new PluralKit.Core.CommandMessage
            {
                Mid = 700000000000000000UL + (ulong)(i * 7919),
                Guild = guildId,
                Channel = 100000000000000000UL + (ulong)(i * 101),
                Sender = 200000000000000000UL + (ulong)(i * 313),
                OriginalMid = 800000000000000000UL + (ulong)(i * 421),
            })
            .ToArray();

        var export = new GuildDataExport(
            guildId,
            "Large Guild",
            exportedAt,
            null,
            Array.Empty<SystemGuildExportRow>(),
            Array.Empty<MemberGuildExportRow>(),
            Array.Empty<AutoproxyExportRow>(),
            Array.Empty<PKMessage>(),
            commandMessages);

        const int maxBytes = 1500;
        var parts = ApplicationCommandAdmin.BuildExportZips(export, maxBytes);

        Assert.True(parts.Count >= 2);
        Assert.All(parts, part => Assert.True(part.Data.Length <= maxBytes));

        var recoveredMids = new HashSet<string>();
        for (var i = 0; i < parts.Count; i++)
        {
            Assert.EndsWith($"-part{i + 1}-of-{parts.Count}.zip", parts[i].Filename);
            using var ms = new MemoryStream(parts[i].Data);
            using var archive = new ZipArchive(ms, ZipArchiveMode.Read);
            foreach (var entry in archive.Entries.Where(e => e.FullName.StartsWith("command_messages", StringComparison.Ordinal)))
            {
                using var reader = new StreamReader(entry.Open());
                var arr = JArray.Parse(reader.ReadToEnd());
                foreach (var item in arr)
                    recoveredMids.Add(item.Value<string>("mid")!);
            }
        }

        Assert.Equal(commandMessages.Length, recoveredMids.Count);
    }

    [Fact]
    public void RecognizesAdminComponentCustomIds()
    {
        Assert.True(ApplicationCommandAdmin.HandlesComponent("admin-transfer:111:222:333:skip"));
        Assert.True(ApplicationCommandAdmin.HandlesComponent("admin-leave:111:222:delete"));
        Assert.True(ApplicationCommandAdmin.HandlesComponent("admin-cancel:111"));
        Assert.False(ApplicationCommandAdmin.HandlesComponent("message-delete"));
    }

    private static T ReadJson<T>(ZipArchive archive, string entryName) where T : JToken
    {
        var entry = archive.GetEntry(entryName);
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry!.Open());
        return (T)JToken.Parse(reader.ReadToEnd());
    }
}