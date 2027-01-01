using ApplicationCommandType = Myriad.Types.ApplicationCommand.ApplicationCommandType;
using Myriad.Types;

namespace PluralKit.Bot;

public partial class ApplicationCommandTree
{
    public static ApplicationCommand Say = new(
        ApplicationCommandType.ChatInput,
        "s",
        "Speak through CopyCat as yourself",
        new[]
        {
            new ApplicationCommandOption(ApplicationCommandOption.OptionType.String, "text",
                "Message text to send")
            {
                Required = true
            },
            new ApplicationCommandOption(ApplicationCommandOption.OptionType.Attachment, "attachment",
                "Optional file to include")
            {
                Required = false
            },
            new ApplicationCommandOption(ApplicationCommandOption.OptionType.String, "reply_to",
                "Optional message link to reply to")
            {
                Required = false
            },
        });

    public static ApplicationCommand Tts = new(
        ApplicationCommandType.ChatInput,
        "tts",
        "Generate a voice clip from text",
        new[]
        {
            new ApplicationCommandOption(ApplicationCommandOption.OptionType.String, "text",
                "Message text to speak")
            {
                Required = true
            },
            new ApplicationCommandOption(ApplicationCommandOption.OptionType.String, "voice",
                "Voice preset")
            {
                Required = true,
                Autocomplete = true
            },
            new ApplicationCommandOption(ApplicationCommandOption.OptionType.Attachment, "attachment",
                "Optional file to include")
            {
                Required = false
            },
            new ApplicationCommandOption(ApplicationCommandOption.OptionType.String, "reply_to",
                "Optional message link or id to reply to")
            {
                Required = false
            },
        });

    public static ApplicationCommand TtsGroup = new(
        ApplicationCommandType.ChatInput,
        "ttsg",
        "Generate a multi-speaker voice clip",
        new[]
        {
            new ApplicationCommandOption(ApplicationCommandOption.OptionType.String, "text",
                "Numbered dialogue using 1:, 2:, and optionally 3:")
            {
                Required = true
            },
            new ApplicationCommandOption(ApplicationCommandOption.OptionType.String, "voice1",
                "Voice for speaker 1")
            {
                Required = true,
                Autocomplete = true
            },
            new ApplicationCommandOption(ApplicationCommandOption.OptionType.String, "voice2",
                "Voice for speaker 2")
            {
                Required = true,
                Autocomplete = true
            },
            new ApplicationCommandOption(ApplicationCommandOption.OptionType.String, "voice3",
                "Optional voice for speaker 3")
            {
                Required = false,
                Autocomplete = true
            },
            new ApplicationCommandOption(ApplicationCommandOption.OptionType.Attachment, "attachment",
                "Optional file to include")
            {
                Required = false
            },
            new ApplicationCommandOption(ApplicationCommandOption.OptionType.String, "reply_to",
                "Optional message link or id to reply to")
            {
                Required = false
            },
        });

    public static ApplicationCommand ProxiedMessageDelete = new(ApplicationCommandType.Message, "\U0000274c Delete message");
    public static ApplicationCommand SayContextMenu = new(ApplicationCommandType.Message, "\U0001f4ac Reply as me");
    public static ApplicationCommand TtsReply = new(ApplicationCommandType.Message, "\U0001f50a Reply as me (TTS)");

    // Interaction context 1 = BOT_DM, integration type 0 = GUILD_INSTALL
    // (only shown in private DMs with the bot, never in servers)
    public static ApplicationCommand Admin = new(
        ApplicationCommandType.ChatInput,
        "admin",
        "Bot owner administration commands (DM only)",
        new[]
        {
            new ApplicationCommandOption(ApplicationCommandOption.OptionType.Subcommand, "servers",
                "List active servers and left servers with saved data")
            {
                Options = new[]
                {
                    new ApplicationCommandOption(ApplicationCommandOption.OptionType.String, "status",
                        "Filter by active servers or left servers with saved data")
                    {
                        Required = false,
                        Choices = new[]
                        {
                            new ApplicationCommandOption.Choice("All", "all"),
                            new ApplicationCommandOption.Choice("Active servers", "active"),
                            new ApplicationCommandOption.Choice("Left servers with saved data", "left"),
                        }
                    },
                }
            },
            new ApplicationCommandOption(ApplicationCommandOption.OptionType.Subcommand, "transfer",
                "Move all saved data from one server to another")
            {
                Options = new[]
                {
                    new ApplicationCommandOption(ApplicationCommandOption.OptionType.String, "source_server",
                        "Source server ID to move data from")
                    {
                        Required = true,
                        Autocomplete = true
                    },
                    new ApplicationCommandOption(ApplicationCommandOption.OptionType.String, "target_server",
                        "Destination server ID to move data into")
                    {
                        Required = true,
                        Autocomplete = true
                    },
                    new ApplicationCommandOption(ApplicationCommandOption.OptionType.String, "on_conflict",
                        "What to do when settings already exist in the destination server")
                    {
                        Required = false,
                        Choices = new[]
                        {
                            new ApplicationCommandOption.Choice("Skip conflicting settings", "skip"),
                            new ApplicationCommandOption.Choice("Overwrite destination settings", "overwrite"),
                        }
                    },
                }
            },
            new ApplicationCommandOption(ApplicationCommandOption.OptionType.Subcommand, "export",
                "Export all saved data for a server as a .zip archive")
            {
                Options = new[]
                {
                    new ApplicationCommandOption(ApplicationCommandOption.OptionType.String, "server",
                        "Server ID to export data for")
                    {
                        Required = true,
                        Autocomplete = true
                    },
                }
            },
            new ApplicationCommandOption(ApplicationCommandOption.OptionType.Subcommand, "leave",
                "Make the bot leave a server")
            {
                Options = new[]
                {
                    new ApplicationCommandOption(ApplicationCommandOption.OptionType.String, "server",
                        "Server ID to leave")
                    {
                        Required = true,
                        Autocomplete = true
                    },
                    new ApplicationCommandOption(ApplicationCommandOption.OptionType.Boolean, "delete_data",
                        "Also permanently delete saved data for this server (default: false)")
                    {
                        Required = false
                    },
                }
            },
        },
        contexts: new[] { 1 },
        integrationTypes: new[] { 0 });
}