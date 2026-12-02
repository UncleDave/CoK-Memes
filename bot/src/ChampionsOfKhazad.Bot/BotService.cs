using ChampionsOfKhazad.Bot.Roster;
using Discord;
using Discord.WebSocket;
using MediatR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ChampionsOfKhazad.Bot;

public class BotService : IHostedService
{
    private readonly DiscordSocketClient _client;
    private readonly ILogger<BotService> _logger;
    private readonly BotOptions _options;
    private readonly NotificationQueue _notificationQueue;
    private readonly BotContextProvider _botContextProvider;
    private readonly bool _rosterEnabled;
    private readonly GuildRosterQueries? _roster;

    public BotService(
        DiscordSocketClient client,
        ILogger<BotService> logger,
        IOptions<BotOptions> options,
        NotificationQueue notificationQueue,
        BotContextProvider botContextProvider,
        GuildRosterOptions? rosterOptions = null,
        GuildRosterQueries? roster = null
    )
    {
        _client = client;
        _logger = logger;
        _options = options.Value;
        _notificationQueue = notificationQueue;
        _botContextProvider = botContextProvider;
        _rosterEnabled = rosterOptions?.Enabled ?? false;
        _roster = roster;

        _client.Ready += ReadyAsync;
        _client.Connected += ConnectedAsync;
        _client.GuildAvailable += GuildAvailableAsync;
        _client.Disconnected += DisconnectedAsync;
        _client.MessageReceived += MessageReceivedAsync;
        _client.SlashCommandExecuted += SlashCommandExecutedAsync;
        _client.AutocompleteExecuted += AutocompleteExecutedAsync;
        _client.UserLeft += UserLeftAsync;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _botContextProvider.IsReady = false;
        _logger.LogInformation("Starting Bot");

        await _client.LoginAsync(TokenType.Bot, _options.Token);

        cancellationToken.ThrowIfCancellationRequested();

        await _client.StartAsync();
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _botContextProvider.IsReady = false;
        await _client.StopAsync();
    }

    private async Task ReadyAsync()
    {
        var guild = _client.GetGuild(_options.GuildId);

        _logger.LogDebug("Guilds: {Guilds}", _client.Guilds.Select(x => x.Id));
        _logger.LogDebug("Guild: {Guild}, channels: {Channels}", guild.Name, guild.Channels.Select(x => x.Name));

        _botContextProvider.BotContext = new BotContext(_client.CurrentUser.Id, guild, _client);
        _botContextProvider.IsReady = true;

        await SlashCommands.RegisterGuildCommandsAsync(guild, _rosterEnabled);

        foreach (var slashCommand in SlashCommands.GlobalCommands)
            await _client.CreateGlobalApplicationCommandAsync(slashCommand.Properties);

        _logger.LogInformation("Bot started");
    }

    internal Task DisconnectedAsync(Exception exception)
    {
        _botContextProvider.IsReady = false;
        return Task.CompletedTask;
    }

    private Task ConnectedAsync() => RestoreReadinessAsync(_client.GetGuild(_options.GuildId));

    private Task GuildAvailableAsync(SocketGuild guild) => RestoreReadinessAsync(guild);

    private Task RestoreReadinessAsync(SocketGuild? guild) =>
        RestoreReadinessAsync(guild, _client.ConnectionState == ConnectionState.Connected && guild is { IsConnected: true });

    internal Task RestoreReadinessAsync(IGuild? guild, bool connectionUsable)
    {
        if (connectionUsable && guild?.Id == _options.GuildId && _botContextProvider.BotContext is { } previous)
        {
            // RESUMED can raise guild availability before restoring CurrentUser.
            _botContextProvider.BotContext = new BotContext(previous.BotId, guild, _client);
            _botContextProvider.IsReady = true;
        }
        return Task.CompletedTask;
    }

    private Task MessageReceivedAsync(SocketMessage message)
    {
        if (message is SocketUserMessage userMessage && !message.Author.IsBot)
            TryEnqueueWhenReady(new MessageReceived(userMessage));

        return Task.CompletedTask;
    }

    private async Task SlashCommandExecutedAsync(SocketSlashCommand command)
    {
        if (!await EnsureReadyAsync(command))
            return;
        var slashCommand = SlashCommands.All.Single(x => x.Properties.Name.Value == command.CommandName);

        // Only the initial Discord acknowledgement is awaited here, never application handlers.
        // Acknowledging before enqueueing keeps the three-second deadline independent of queue backlog.
        await slashCommand.AcknowledgeAsync(command);

        if (!TryEnqueueWhenReady(slashCommand.CreateNotification(command)))
            await command.FollowupAsync("I'm unavailable just now. Please try again shortly.", ephemeral: true);
    }

    private Task AutocompleteExecutedAsync(SocketAutocompleteInteraction interaction)
    {
        if (interaction.Data.CommandName == SlashCommands.Character.Properties.Name.Value)
        {
            var current = interaction.Data.Current;
            // Autocomplete can't defer, and waiting on Mongo here would block the gateway.
            _ = Task.Run(() => RespondToCharacterAutocompleteAsync(interaction, current?.Name, current?.Value as string));
        }
        return Task.CompletedTask;
    }

    internal async Task RespondToCharacterAutocompleteAsync(IAutocompleteInteraction interaction, string? optionName, string? input)
    {
        AutocompleteResult[] choices = [];
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            if (
                _rosterEnabled
                && _roster is { } roster
                && _botContextProvider.IsReady
                && _botContextProvider.BotContext is not null
                && optionName == CharacterSlashCommand.NameOption
                && interaction.GuildId is { } guildId
            )
                choices = await CharacterSlashCommand.CompleteNameAsync(roster, guildId, input, deadline.Token).WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _logger.LogDebug("Character autocomplete lookup failed: {FailureCategory}", exception.GetType().Name);
        }

        try
        {
            await interaction.RespondAsync(choices);
        }
        catch (Exception exception)
        {
            _logger.LogDebug("Character autocomplete response failed: {FailureCategory}", exception.GetType().Name);
        }
    }

    private Task UserLeftAsync(SocketGuild guild, SocketUser user)
    {
        TryEnqueueWhenReady(new UserLeft(user));
        return Task.CompletedTask;
    }

    internal bool TryEnqueueWhenReady(INotification notification) =>
        _botContextProvider.IsReady && _botContextProvider.BotContext is not null && _notificationQueue.TryEnqueue(notification);

    internal async Task<bool> EnsureReadyAsync(IDiscordInteraction interaction)
    {
        if (_botContextProvider.IsReady && _botContextProvider.BotContext is not null)
            return true;
        await interaction.RespondAsync(
            "I'm starting up or reconnecting. Please try again shortly.",
            ephemeral: true,
            allowedMentions: AllowedMentions.None
        );
        return false;
    }
}
