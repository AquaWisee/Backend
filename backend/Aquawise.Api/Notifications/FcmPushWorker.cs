using Aquawise.Api.Data;
using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Google.Apis.Auth.OAuth2;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Notifications;

public sealed class FirebaseOptions
{
    /// <summary>Path of the service-account JSON (Firebase console → Project settings → Service accounts).</summary>
    public string? CredentialsPath { get; set; }
}

/// <summary>
/// Sends queued notifications through FCM HTTP v1 (FR-7.2) off the request path, so an
/// API call never waits on Google. Sets delivered_at when at least one device accepted
/// it (SC-9) and drops tokens FCM reports as unregistered. Without Firebase configured it
/// only logs, so local development still works.
/// </summary>
public sealed class FcmPushWorker(PushQueue queue, IServiceScopeFactory scopes, FirebaseOptions options,
    ILogger<FcmPushWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var messaging = Init();
        await foreach (var id in queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await SendAsync(messaging, id, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The notification row is saved; the user still sees it in the app's list.
                logger.LogWarning(ex, "Push for notification {Id} failed", id);
            }
        }
    }

    private FirebaseMessaging? Init()
    {
        if (string.IsNullOrWhiteSpace(options.CredentialsPath))
        {
            logger.LogWarning("Firebase:CredentialsPath is not set: push notifications are logged, not sent");
            return null;
        }
        try
        {
            var credential = CredentialFactory.FromFile<ServiceAccountCredential>(options.CredentialsPath)
                .ToGoogleCredential();
            var app = FirebaseApp.DefaultInstance ?? FirebaseApp.Create(new AppOptions { Credential = credential });
            logger.LogInformation("FCM push enabled for project {Project}", app.Options.ProjectId);
            return FirebaseMessaging.GetMessaging(app);
        }
        catch (Exception ex)
        {
            // A bad key file must not stop the API: pushes are logged until it is fixed.
            logger.LogError(ex, "Firebase credentials at {Path} could not be loaded: push disabled", options.CredentialsPath);
            return null;
        }
    }

    private async Task SendAsync(FirebaseMessaging? messaging, Guid id, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AquawiseDbContext>();
        var n = await db.Notifications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (n is null) return;
        var tokens = await db.DeviceTokens.AsNoTracking().Where(t => t.UserId == n.RecipientUserId)
            .Select(t => t.Token).ToListAsync(ct);

        if (messaging is null)
        {
            logger.LogInformation("Push skipped (no Firebase): {Type} to {User} on {Tokens} device(s): {Title}",
                n.Type, n.RecipientUserId, tokens.Count, n.Title);
            return;
        }
        if (tokens.Count == 0) return;

        // contract §6: data values are all strings
        var data = new Dictionary<string, string> { ["type"] = n.Type, ["notificationId"] = n.Id.ToString() };
        if (n.WorkOrderId is { } wo) data["workOrderId"] = wo.ToString();
        if (n.AlertId is { } alert) data["alertId"] = alert.ToString();

        // The apps send FCM registration tokens (contract §6, firebase_messaging getToken), which HTTP v1
        // still addresses with "token". FirebaseAdmin 3.7 marks it obsolete in favour of installation ids.
#pragma warning disable CS0618
        var messages = tokens.Select(t => new Message
        {
            Token = t,
            Notification = new FirebaseAdmin.Messaging.Notification { Title = n.Title, Body = n.Body },
            Data = data,
            Android = new AndroidConfig { Priority = Priority.High },
        }).ToList();
#pragma warning restore CS0618
        var result = await messaging.SendEachAsync(messages, ct);

        if (result.SuccessCount > 0)
            await db.Notifications.Where(x => x.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.DeliveredAt, DateTimeOffset.UtcNow), ct);

        var dead = result.Responses.Select((r, i) => (r, Token: tokens[i]))
            .Where(x => x.r.Exception?.MessagingErrorCode == MessagingErrorCode.Unregistered)
            .Select(x => x.Token).ToList();
        if (dead.Count > 0)
            await db.DeviceTokens.Where(t => dead.Contains(t.Token)).ExecuteDeleteAsync(ct);

        logger.LogInformation("Push {Type} to {User}: {Ok}/{Total} delivered", n.Type, n.RecipientUserId,
            result.SuccessCount, messages.Count);
    }
}
