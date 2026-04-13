using Microsoft.EntityFrameworkCore;
using NCBA.DCL.Data;
using NCBA.DCL.Models;

namespace NCBA.DCL.Services;

public sealed class ComplianceDocumentExpiryReminderService : BackgroundService
{
    private static readonly TimeSpan ScanInterval = TimeSpan.FromHours(12);
    private static readonly int[] ReminderLeadDays = [3];
    private const string ComplianceCategoryName = "Compliance Documents";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ComplianceDocumentExpiryReminderService> _logger;

    public ComplianceDocumentExpiryReminderService(
        IServiceScopeFactory scopeFactory,
        ILogger<ComplianceDocumentExpiryReminderService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await ProcessRemindersAsync(stoppingToken);

        using var timer = new PeriodicTimer(ScanInterval);
        while (!stoppingToken.IsCancellationRequested
            && await timer.WaitForNextTickAsync(stoppingToken))
        {
            await ProcessRemindersAsync(stoppingToken);
        }
    }

    private async Task ProcessRemindersAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var today = DateTime.UtcNow.Date;
            var reminderWindowEnd = today.AddDays(ReminderLeadDays.Max() + 1);

            var expiringDocuments = await context.Documents
                .Where(document => document.ExpiryDate.HasValue
                    && document.ExpiryDate.Value.Date >= today
                    && document.ExpiryDate.Value.Date < reminderWindowEnd
                    && document.DocumentCategory.Category == ComplianceCategoryName)
                .Select(document => new
                {
                    document.Id,
                    document.Name,
                    document.ExpiryDate,
                    ChecklistId = document.DocumentCategory.ChecklistId,
                    ChecklistDclNo = document.DocumentCategory.Checklist.DclNo,
                    CreatedById = document.DocumentCategory.Checklist.CreatedById,
                    AssignedToRMId = document.DocumentCategory.Checklist.AssignedToRMId,
                    AssignedToCoCheckerId = document.DocumentCategory.Checklist.AssignedToCoCheckerId,
                })
                .ToListAsync(cancellationToken);

            foreach (var document in expiringDocuments)
            {
                if (!document.ExpiryDate.HasValue)
                {
                    continue;
                }

                var daysRemaining = (document.ExpiryDate.Value.Date - today).Days;
                if (!ReminderLeadDays.Contains(daysRemaining))
                {
                    continue;
                }

                var documentName = string.IsNullOrWhiteSpace(document.Name)
                    ? "Compliance document"
                    : document.Name.Trim();
                var checklistLabel = string.IsNullOrWhiteSpace(document.ChecklistDclNo)
                    ? document.ChecklistId.ToString()
                    : document.ChecklistDclNo.Trim();
                var expiryDateText = document.ExpiryDate.Value.ToString("dd MMM yyyy");
                var message = $"{documentName} for checklist {checklistLabel} expires in {daysRemaining} days on {expiryDateText}.";

                var recipientIds = new[]
                    {
                        document.CreatedById,
                        document.AssignedToRMId,
                        document.AssignedToCoCheckerId,
                    }
                    .Where(userId => userId.HasValue)
                    .Select(userId => userId!.Value)
                    .Distinct()
                    .ToList();

                foreach (var recipientId in recipientIds)
                {
                    var alreadySentToday = await context.Notifications.AnyAsync(
                        notification => notification.UserId == recipientId
                            && notification.Message == message
                            && notification.CreatedAt >= today,
                        cancellationToken);

                    if (alreadySentToday)
                    {
                        continue;
                    }

                    context.Notifications.Add(new Notification
                    {
                        Id = Guid.NewGuid(),
                        UserId = recipientId,
                        Message = message,
                        Read = false,
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow,
                    });
                }
            }

            await context.SaveChangesAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to process compliance document expiry reminders");
        }
    }
}