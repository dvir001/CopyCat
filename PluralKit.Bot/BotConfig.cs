namespace PluralKit.Bot;

public class BotConfig
{
    public string Token { get; set; }
    public ulong ClientId { get; set; }
    public string? OwnerIds { get; set; }

    public Dictionary<string, SocialLinkReplacerConfig> SocialLinkReplacers { get; set; } = new();

    public HashSet<ulong> GetOwnerIds() => ParseOwnerIds(OwnerIds);

    public static HashSet<ulong> ParseOwnerIds(string? raw)
    {
        var result = new HashSet<ulong>();
        if (string.IsNullOrWhiteSpace(raw))
            return result;

        foreach (var part in raw.Split(','))
        {
            var token = part.Trim();
            if (token.Length == 0)
                continue;

            if (!TryParseSnowflake(token, out var id))
                throw new FormatException("BOT_OWNER_IDS must be a comma-separated list of Discord user IDs.");

            result.Add(id);
        }

        return result;
    }

    public static bool TryParseSnowflake(string? raw, out ulong id)
    {
        id = 0;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var token = raw.Trim();
        if (token.Length is < 15 or > 21)
            return false;

        foreach (var ch in token)
        {
            if (ch is < '0' or > '9')
                return false;
        }

        if (!ulong.TryParse(token, out var parsed) || parsed == 0 || parsed >= (1UL << 63))
            return false;

        id = parsed;
        return true;
    }

    public int? MaxShardConcurrency { get; set; }

    public ClusterSettings? Cluster { get; set; }

    public string? GatewayQueueUrl { get; set; }
    public bool UseRedisRatelimiter { get; set; } = false;

    public string? HttpCacheUrl { get; set; }
    public bool HttpUseInnerCache { get; set; } = false;

    public string? HttpListenerAddr { get; set; }
    public bool DisableGateway { get; set; } = false;
    public string? EventAwaiterTarget { get; set; }

    public string? DiscordBaseUrl { get; set; }
    public string? AvatarServiceUrl { get; set; }

    public bool DisableErrorReporting { get; set; } = false;

    public bool IsBetaBot { get; set; } = false!;
    public string BetaBotAPIUrl { get; set; }

    public record ClusterSettings
    {
        // this is zero-indexed
        public string NodeName { get; set; }
        public int TotalShards { get; set; }
        public int TotalNodes { get; set; }

        // Node name eg. "pluralkit-3", want to extract the 3. blame k8s :p
        public int NodeIndex => int.Parse(NodeName.Split("-").Last());
    }
}

public class SocialLinkReplacerConfig
{
    public string SourceHosts { get; set; }
    public string ReplacementHost { get; set; }
    public string? PathPattern { get; set; }
    public string? PathReplacement { get; set; }
    public bool IncludeSubdomainInPath { get; set; }
    public string? ResolverUrl { get; set; }
    public string? ResolvedUrlTemplate { get; set; }
}