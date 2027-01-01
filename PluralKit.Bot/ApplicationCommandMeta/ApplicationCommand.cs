using ApplicationCommandType = Myriad.Types.ApplicationCommand.ApplicationCommandType;
using Myriad.Types;

namespace PluralKit.Bot;

public class ApplicationCommand
{
    public ApplicationCommand(ApplicationCommandType type, string name, string? description = null,
                              ApplicationCommandOption[]? options = null, int[]? contexts = null,
                              int[]? integrationTypes = null)
    {
        Type = type;
        Name = name;
        Description = description;
        Options = options;
        Contexts = contexts;
        IntegrationTypes = integrationTypes;
    }

    public ApplicationCommandType Type { get; }
    public string Name { get; }
    public string Description { get; }
    public ApplicationCommandOption[]? Options { get; }
    public int[]? Contexts { get; }
    public int[]? IntegrationTypes { get; }
}