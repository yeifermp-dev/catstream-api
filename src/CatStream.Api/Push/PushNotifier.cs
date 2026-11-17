using Dapper;
using Npgsql;

namespace CatStream.Api;

public sealed class PushNotifier
{
    public const int PageSize = 100;
    private const int ExpoBatchSize = 100;

    private readonly NpgsqlDataSource? _dataSource;
    private readonly ExpoPushClient? _expo;
    private readonly IWebPushSender? _webPush;
    private readonly CatStreamSettings _settings;
    private readonly ILogger<PushNotifier> _logger;

    static PushNotifier()
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
    }

    public PushNotifier(
        NpgsqlDataSource? dataSource,
        ExpoPushClient? expo,
        CatStreamSettings settings,
        ILogger<PushNotifier> logger,
        IWebPushSender? webPush = null)
    {
        _dataSource = dataSource;
        _expo = expo;
        _settings = settings;
        _logger = logger;
        _webPush = webPush;
    }

    public async Task PollAsync(CancellationToken cancellationToken)
    {
        if (_dataSource is null)
        {
            _logger.LogWarning("push is enabled but no database is configured");
            return;
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await CheckReceiptsAsync(connection, cancellationToken);

        var state = await connection.QuerySingleAsync<StateRow>(new CommandDefinition(
            "SELECT initialized, cursor_at, cursor_id FROM push_state WHERE id = 1",
            cancellationToken: cancellationToken));
        if (!state.Initialized)
        {
            var latest = await connection.QuerySingleOrDefaultAsync<CursorRow>(new CommandDefinition(
                "SELECT created_at, id FROM events ORDER BY created_at DESC, id DESC LIMIT 1",
                cancellationToken: cancellationToken));
            await SaveCursorAsync(connection, latest?.CreatedAt, latest?.Id, cancellationToken);
            _logger.LogInformation("push cursor initialized");
            return;
        }

        while (true)
        {
            var rows = (await connection.QueryAsync<EventNotice>(new CommandDefinition(
                """
                SELECT id, camera_id, cat, activity, created_at
                FROM events
                WHERE (
                    @CursorAt::timestamptz IS NULL
                    OR created_at > @CursorAt
                    OR (created_at = @CursorAt AND id > @CursorId)
                )
                ORDER BY created_at, id
                LIMIT @Limit
                """,
                new { CursorAt = state.CursorAt, CursorId = state.CursorId, Limit = PageSize },
                cancellationToken: cancellationToken))).AsList();
            if (rows.Count == 0)
            {
                return;
            }

            var tokens = _expo is null
                ? []
                : (await connection.QueryAsync<string>(new CommandDefinition(
                    "SELECT token FROM push_tokens WHERE disabled_at IS NULL ORDER BY token",
                    cancellationToken: cancellationToken))).AsList();
            var pending = await SelectPendingAsync(connection, rows, cancellationToken);
            var delivered = false;
            if (_expo is not null && tokens.Count > 0 && pending.Count > 0)
            {
                await SendAsync(connection, tokens, pending, cancellationToken);
                delivered = true;
            }

            if (_webPush is not null && pending.Count > 0 && await SendWebAsync(connection, pending, cancellationToken))
            {
                delivered = true;
            }

            if (delivered)
            {
                await MarkSentAsync(connection, pending, cancellationToken);
            }

            var last = rows[^1];
            await SaveCursorAsync(connection, last.CreatedAt, last.Id, cancellationToken);
            state = new StateRow { Initialized = true, CursorAt = last.CreatedAt, CursorId = last.Id };
            if (rows.Count < PageSize)
            {
                return;
            }
        }
    }

    private async Task<List<EventNotice>> SelectPendingAsync(
        NpgsqlConnection connection,
        IReadOnlyList<EventNotice> rows,
        CancellationToken cancellationToken)
    {
        var ids = rows.Select(row => row.Id).ToArray();
        var sent = (await connection.QueryAsync<Guid>(new CommandDefinition(
            "SELECT event_id FROM push_sent WHERE event_id = ANY(@Ids)",
            new { Ids = ids },
            cancellationToken: cancellationToken))).ToHashSet();
        var cats = rows.Select(row => row.Cat).Distinct(StringComparer.Ordinal).ToArray();
        var lastSentRows = await connection.QueryAsync<CatSentRow>(new CommandDefinition(
            "SELECT cat, MAX(sent_at) AS sent_at FROM push_sent WHERE cat = ANY(@Cats) GROUP BY cat",
            new { Cats = cats },
            cancellationToken: cancellationToken));
        var lastSent = lastSentRows.ToDictionary(row => row.Cat, row => row.SentAt, StringComparer.Ordinal);
        var now = DateTime.UtcNow;
        var pending = new List<EventNotice>();
        foreach (var row in rows)
        {
            if (sent.Contains(row.Id) || !Wanted(row))
            {
                continue;
            }

            if (_settings.Push.MinInterval > TimeSpan.Zero
                && lastSent.TryGetValue(row.Cat, out var previous)
                && now - AsUtc(previous) < _settings.Push.MinInterval)
            {
                continue;
            }

            pending.Add(row);
            lastSent[row.Cat] = now;
        }

        return pending;
    }

    private bool Wanted(EventNotice row)
    {
        if (string.IsNullOrWhiteSpace(row.Cat) || string.IsNullOrWhiteSpace(row.Activity))
        {
            return false;
        }

        if (!_settings.Push.Activities.Contains(row.Activity))
        {
            return false;
        }

        return _settings.Push.CameraIds.Count == 0 || _settings.Push.CameraIds.Contains(row.CameraId);
    }

    private async Task SendAsync(
        NpgsqlConnection connection,
        IReadOnlyList<string> tokens,
        IReadOnlyList<EventNotice> pending,
        CancellationToken cancellationToken)
    {
        var expo = _expo ?? throw new InvalidOperationException("Expo push is not configured.");
        var messages = new List<ExpoMessage>(pending.Count * tokens.Count);
        foreach (var row in pending)
        {
            var body = row.Cat + " is " + row.Activity;
            var data = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["eventId"] = row.Id.ToString("D"),
                ["cameraId"] = row.CameraId,
            };
            foreach (var token in tokens)
            {
                messages.Add(new ExpoMessage(token, body, data));
            }
        }

        for (var offset = 0; offset < messages.Count; offset += ExpoBatchSize)
        {
            var chunk = messages.Skip(offset).Take(ExpoBatchSize).ToArray();
            var tickets = await expo.SendAsync(chunk, cancellationToken);
            await StoreTicketsAsync(connection, tickets, cancellationToken);
        }

        _logger.LogInformation("push sent {Events} events to {Tokens} tokens", pending.Count, tokens.Count);
    }

    private async Task<bool> SendWebAsync(
        NpgsqlConnection connection,
        IReadOnlyList<EventNotice> pending,
        CancellationToken cancellationToken)
    {
        var subscriptions = (await connection.QueryAsync<WebSubRow>(new CommandDefinition(
            """
            SELECT id, endpoint, p256dh, auth
            FROM web_push_subscriptions
            ORDER BY id
            """,
            cancellationToken: cancellationToken))).AsList();
        if (subscriptions.Count == 0 || _webPush is null)
        {
            return false;
        }

        var active = subscriptions.ToList();
        foreach (var row in pending)
        {
            var payload = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["title"] = "CatStream",
                ["body"] = row.Cat + " is " + row.Activity,
                ["url"] = "/events",
                ["eventId"] = row.Id.ToString("D"),
                ["tag"] = "event-" + row.Id.ToString("D"),
            });
            var message = new WebPushMessage(payload, row.Id.ToString("N"));
            foreach (var subscription in active.ToArray())
            {
                var target = new WebPushSubscriptionTarget(subscription.Id, subscription.Endpoint, subscription.P256dh, subscription.Auth);
                WebPushSendResult result;
                try
                {
                    result = await _webPush.SendAsync(target, message, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        "web push failed for subscription {SubscriptionId} status {StatusCode} error {ErrorType}",
                        subscription.Id,
                        0,
                        ex.GetType().Name);
                    await IncrementFailureAsync(connection, subscription.Id, cancellationToken);
                    continue;
                }

                if (result.Result == WebPushResult.Sent)
                {
                    await connection.ExecuteAsync(new CommandDefinition(
                        """
                        UPDATE web_push_subscriptions
                        SET last_success_at = now(), failure_count = 0
                        WHERE id = @Id
                        """,
                        new { subscription.Id },
                        cancellationToken: cancellationToken));
                    continue;
                }

                if (result.Result == WebPushResult.Gone)
                {
                    await connection.ExecuteAsync(new CommandDefinition(
                        "DELETE FROM web_push_subscriptions WHERE id = @Id",
                        new { subscription.Id },
                        cancellationToken: cancellationToken));
                    active.Remove(subscription);
                    _logger.LogInformation("web push subscription {SubscriptionId} removed status {StatusCode}", subscription.Id, result.StatusCode ?? 0);
                    continue;
                }

                await IncrementFailureAsync(connection, subscription.Id, cancellationToken);
                _logger.LogWarning(
                    "web push failed for subscription {SubscriptionId} status {StatusCode}",
                    subscription.Id,
                    result.StatusCode ?? 0);
            }
        }

        _logger.LogInformation("web push sent {Events} events to {Subscriptions} subscriptions", pending.Count, subscriptions.Count);
        return true;
    }

    private static async Task IncrementFailureAsync(NpgsqlConnection connection, long id, CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE web_push_subscriptions SET failure_count = failure_count + 1 WHERE id = @Id",
            new { Id = id },
            cancellationToken: cancellationToken));
    }

    private static async Task MarkSentAsync(NpgsqlConnection connection, IReadOnlyList<EventNotice> pending, CancellationToken cancellationToken)
    {
        var sentAt = DateTime.UtcNow;
        foreach (var row in pending)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO push_sent (event_id, cat, sent_at)
                VALUES (@EventId, @Cat, @SentAt)
                ON CONFLICT (event_id) DO NOTHING
                """,
                new { EventId = row.Id, Cat = row.Cat, SentAt = sentAt },
                cancellationToken: cancellationToken));
        }
    }

    private async Task CheckReceiptsAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (_expo is null)
        {
            return;
        }

        var expo = _expo;
        var readyAt = DateTime.UtcNow - _settings.Push.ReceiptDelay;
        var tickets = (await connection.QueryAsync<TicketRow>(new CommandDefinition(
            """
            SELECT ticket_id, token, created_at
            FROM push_tickets
            WHERE created_at <= @ReadyAt
            ORDER BY created_at
            LIMIT 300
            """,
            new { ReadyAt = readyAt },
            cancellationToken: cancellationToken))).AsList();
        if (tickets.Count == 0)
        {
            return;
        }

        var receipts = await expo.GetReceiptsAsync(tickets.Select(ticket => ticket.TicketId).ToArray(), cancellationToken);
        var disable = new List<string>();
        var done = new List<string>();
        var staleBefore = DateTime.UtcNow.AddHours(-24);
        foreach (var ticket in tickets)
        {
            if (!receipts.TryGetValue(ticket.TicketId, out var error))
            {
                if (AsUtc(ticket.CreatedAt) < staleBefore)
                {
                    done.Add(ticket.TicketId);
                }

                continue;
            }

            done.Add(ticket.TicketId);
            if (error == ExpoPushClient.DeviceNotRegistered)
            {
                disable.Add(ticket.Token);
            }
        }

        await DisableAsync(connection, disable, cancellationToken);
        if (done.Count > 0)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM push_tickets WHERE ticket_id = ANY(@Ids)",
                new { Ids = done.ToArray() },
                cancellationToken: cancellationToken));
        }
    }

    private async Task StoreTicketsAsync(NpgsqlConnection connection, IReadOnlyList<ExpoTicket> tickets, CancellationToken cancellationToken)
    {
        var disable = new List<string>();
        var keep = new List<ExpoTicket>();
        foreach (var ticket in tickets)
        {
            if (ticket.Error == ExpoPushClient.DeviceNotRegistered)
            {
                disable.Add(ticket.Token);
            }

            if (ticket.Ok && !string.IsNullOrEmpty(ticket.Id))
            {
                keep.Add(ticket);
            }
        }

        await DisableAsync(connection, disable, cancellationToken);
        if (keep.Count == 0)
        {
            return;
        }

        foreach (var ticket in keep)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO push_tickets (ticket_id, token)
                VALUES (@TicketId, @Token)
                ON CONFLICT (ticket_id) DO NOTHING
                """,
                new { TicketId = ticket.Id, Token = ticket.Token },
                cancellationToken: cancellationToken));
        }
    }

    private static async Task DisableAsync(NpgsqlConnection connection, IReadOnlyList<string> tokens, CancellationToken cancellationToken)
    {
        if (tokens.Count == 0)
        {
            return;
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE push_tokens SET disabled_at = now() WHERE token = ANY(@Tokens) AND disabled_at IS NULL",
            new { Tokens = tokens.Distinct(StringComparer.Ordinal).ToArray() },
            cancellationToken: cancellationToken));
    }

    private static async Task SaveCursorAsync(NpgsqlConnection connection, DateTime? cursorAt, Guid? cursorId, CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE push_state
            SET initialized = true, cursor_at = @CursorAt, cursor_id = @CursorId
            WHERE id = 1
            """,
            new { CursorAt = cursorAt, CursorId = cursorId },
            cancellationToken: cancellationToken));
    }

    private static DateTime AsUtc(DateTime value)
    {
        return value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
    }

    private sealed class StateRow
    {
        public bool Initialized { get; set; }
        public DateTime? CursorAt { get; set; }
        public Guid? CursorId { get; set; }
    }

    private sealed class CursorRow
    {
        public DateTime CreatedAt { get; set; }
        public Guid Id { get; set; }
    }

    private sealed class EventNotice
    {
        public Guid Id { get; set; }
        public string CameraId { get; set; } = "";
        public string Cat { get; set; } = "";
        public string Activity { get; set; } = "";
        public DateTime CreatedAt { get; set; }
    }

    private sealed class CatSentRow
    {
        public string Cat { get; set; } = "";
        public DateTime SentAt { get; set; }
    }

    private sealed class TicketRow
    {
        public string TicketId { get; set; } = "";
        public string Token { get; set; } = "";
        public DateTime CreatedAt { get; set; }
    }

    private sealed class WebSubRow
    {
        public long Id { get; set; }
        public string Endpoint { get; set; } = "";
        public string P256dh { get; set; } = "";
        public string Auth { get; set; } = "";
    }
}
