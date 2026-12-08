using MediCare.Data;
using MediCare.Models;
using MediCare.Services.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace MediCare.BackgroundServices;

public sealed class OutboxDispatcherBackgroundService(
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<OutboxDispatcherBackgroundService> logger) : BackgroundService
{
    private const int MaximumAttempts = 5;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ProcessingLease = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval, timeProvider);
        do
        {
            try
            {
                await DispatchBatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Outbox dispatch batch failed.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task DispatchBatchAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var emailService = scope.ServiceProvider.GetRequiredService<IEmailService>();
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var candidates = await context.OutboxMessages
            .AsNoTracking()
            .Where(message =>
                message.Status == "Pending" &&
                message.AvailableAtUtc <= now &&
                (!message.LockedUntilUtc.HasValue || message.LockedUntilUtc < now))
            .OrderBy(message => message.AvailableAtUtc)
            .ThenBy(message => message.Id)
            .Select(message => message.Id)
            .Take(25)
            .ToListAsync(cancellationToken);

        foreach (var messageId in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ProcessOneAsync(context, emailService, messageId, cancellationToken);
        }
    }

    private async Task ProcessOneAsync(
        AppDbContext context,
        IEmailService emailService,
        long messageId,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var claimed = await context.OutboxMessages
            .Where(message =>
                message.Id == messageId &&
                message.Status == "Pending" &&
                message.AvailableAtUtc <= now &&
                (!message.LockedUntilUtc.HasValue || message.LockedUntilUtc < now))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(message => message.Status, "Processing")
                .SetProperty(message => message.LockedUntilUtc, now.Add(ProcessingLease)),
                cancellationToken);

        if (claimed != 1)
            return;

        var message = await context.OutboxMessages
            .FirstAsync(item => item.Id == messageId, cancellationToken);
        var attemptNumber = message.Attempts + 1;

        try
        {
            if (message.EventType != "EmergencyCaregiverEmail" ||
                !message.RecipientUserId.HasValue)
            {
                throw new InvalidOperationException("Unsupported outbox event type.");
            }

            var delivery = await context.EmergencyAlerts
                .AsNoTracking()
                .Where(alert => alert.Id == message.AggregateId)
                .Select(alert => new
                {
                    Alert = alert,
                    PatientName = alert.Patient.User.Name,
                    Recipient = context.Users
                        .Where(user => user.Id == message.RecipientUserId.Value)
                        .Select(user => new
                        {
                            user.Id,
                            user.Name,
                            user.Email,
                            user.NotificationPreference
                        })
                        .FirstOrDefault(),
                    Approved = context.CaregiverPatients.Any(link =>
                        link.PatientId == alert.PatientId &&
                        link.Caregiver.UserId == message.RecipientUserId.Value &&
                        link.Status == "APPROVED" &&
                        (link.Permissions & CaregiverPermission.ReceiveEmergencyAlerts) ==
                            CaregiverPermission.ReceiveEmergencyAlerts)
                })
                .FirstOrDefaultAsync(cancellationToken);

            if (delivery == null || delivery.Recipient == null || !delivery.Approved)
            {
                await CompleteSkippedAsync(
                    context, message, attemptNumber, "AccessRevoked", cancellationToken);
                return;
            }

            var preferences = delivery.Recipient.NotificationPreference;
            if (preferences is { EmailNotifications: false } ||
                preferences is { EmergencyAlerts: false })
            {
                await CompleteSkippedAsync(
                    context, message, attemptNumber, "PreferenceDisabled", cancellationToken);
                return;
            }

            await emailService.SendEmailAsync(
                delivery.Recipient.Email,
                "Emergency alert - MediCare",
                $"Hello {delivery.Recipient.Name},\n\n" +
                $"{delivery.PatientName} created an emergency alert.\n\n" +
                $"Message: {delivery.Alert.Message}\n\n" +
                "Please contact the patient and use local professional emergency services when needed. " +
                "MediCare does not replace emergency services.");

            message.Status = "Sent";
            message.Attempts = attemptNumber;
            message.ProcessedAtUtc = timeProvider.GetUtcNow().UtcDateTime;
            message.LockedUntilUtc = null;
            message.LastError = null;
            context.OutboxDeliveryAttempts.Add(new OutboxDeliveryAttempt
            {
                OutboxMessageId = message.Id,
                AttemptNumber = attemptNumber,
                Channel = "Email",
                Status = "ProviderAccepted",
                AttemptedAtUtc = message.ProcessedAtUtc.Value
            });
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var failedAt = timeProvider.GetUtcNow().UtcDateTime;
            message.Attempts = attemptNumber;
            message.Status = attemptNumber >= MaximumAttempts ? "Failed" : "Pending";
            message.AvailableAtUtc = failedAt.AddSeconds(Math.Pow(2, attemptNumber) * 5);
            message.LockedUntilUtc = null;
            message.ProcessedAtUtc = attemptNumber >= MaximumAttempts ? failedAt : null;
            message.LastError = exception.GetType().Name;
            context.OutboxDeliveryAttempts.Add(new OutboxDeliveryAttempt
            {
                OutboxMessageId = message.Id,
                AttemptNumber = attemptNumber,
                Channel = "Email",
                Status = "Failed",
                AttemptedAtUtc = failedAt,
                ErrorCode = exception.GetType().Name
            });
            await context.SaveChangesAsync(cancellationToken);
            logger.LogWarning(
                "Outbox message {OutboxMessageId} attempt {AttemptNumber} failed.",
                message.Id,
                attemptNumber);
        }

        await UpdateEmergencyDeliveryStatusAsync(
            context, message.AggregateId, cancellationToken);
    }

    private async Task CompleteSkippedAsync(
        AppDbContext context,
        OutboxMessage message,
        int attemptNumber,
        string reason,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        message.Status = "Cancelled";
        message.Attempts = attemptNumber;
        message.ProcessedAtUtc = now;
        message.LockedUntilUtc = null;
        message.LastError = reason;
        context.OutboxDeliveryAttempts.Add(new OutboxDeliveryAttempt
        {
            OutboxMessageId = message.Id,
            AttemptNumber = attemptNumber,
            Channel = "Email",
            Status = "Skipped",
            AttemptedAtUtc = now,
            ErrorCode = reason
        });
        await context.SaveChangesAsync(cancellationToken);
    }

    private static async Task UpdateEmergencyDeliveryStatusAsync(
        AppDbContext context,
        int emergencyId,
        CancellationToken cancellationToken)
    {
        var statuses = await context.OutboxMessages
            .AsNoTracking()
            .Where(message =>
                message.EventType == "EmergencyCaregiverEmail" &&
                message.AggregateId == emergencyId)
            .Select(message => message.Status)
            .ToListAsync(cancellationToken);

        var status = statuses.Count == 0 ? "NotConfigured" :
            statuses.Any(value => value is "Pending" or "Processing") ? "Processing" :
            statuses.All(value => value == "Sent") ? "Sent" :
            statuses.Any(value => value == "Sent") ? "PartiallySent" :
            statuses.All(value => value == "Cancelled") ? "Cancelled" : "Failed";

        await context.EmergencyAlerts
            .Where(alert => alert.Id == emergencyId)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(alert => alert.DeliveryStatus, status),
                cancellationToken);
    }
}
