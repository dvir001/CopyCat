using System.Text.Json.Serialization;

using Myriad.Types;

namespace Myriad.Rest.Types;

public record ApplicationCommandRequest
{
    public ApplicationCommand.ApplicationCommandType Type { get; init; }
    public string Name { get; init; }
    public string Description { get; init; }
    public List<ApplicationCommandOption>? Options { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? Contexts { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? IntegrationTypes { get; init; }
}