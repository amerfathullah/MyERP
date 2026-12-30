using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Support.Entities;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Support.BackgroundJobs;

/// <summary>
/// Auto-closes replied support tickets that have been inactive for N days.
/// ERPNext equivalent: support/doctype/issue/issue.py auto_close_tickets (daily scheduler).
/// Honors per-company <see cref="SupportSettings.CloseIssueAfterDays"/>; disables auto-close when set to null or &lt;= 0.
/// </summary>
public class IssueAutoCloseJob : AsyncBackgroundJob<IssueAutoCloseJobArgs>, ITransientDependency
{
    private readonly IRepository<Issue, Guid> _repository;
    private readonly IRepository<SupportSettings, Guid> _supportSettingsRepository;
    private readonly ILogger<IssueAutoCloseJob> _logger;

    public IssueAutoCloseJob(
        IRepository<Issue, Guid> repository,
        IRepository<SupportSettings, Guid> supportSettingsRepository,
        ILogger<IssueAutoCloseJob> logger)
    {
        _repository = repository;
        _supportSettingsRepository = supportSettingsRepository;
        _logger = logger;
    }

    public override async Task ExecuteAsync(IssueAutoCloseJobArgs args)
    {
        var asOfDate = (args.AsOfDate ?? MalaysiaTime.Now).Date;
        int inactiveDays;
        if (args.InactiveDays > 0)
        {
            inactiveDays = args.InactiveDays;
        }
        else
        {
            var settingsQuery = await _supportSettingsRepository.GetQueryableAsync();
            var settings = settingsQuery.FirstOrDefault(s => s.CompanyId == args.CompanyId);
            if (settings != null)
            {
                if (!settings.CloseIssueAfterDays.HasValue || settings.CloseIssueAfterDays.Value <= 0)
                {
                    _logger.LogInformation(
                        "IssueAutoCloseJob: Auto-close disabled in SupportSettings for company {CompanyId}",
                        args.CompanyId);
                    return;
                }

                inactiveDays = settings.CloseIssueAfterDays.Value;
            }
            else
            {
                inactiveDays = 7;
            }
        }

        var cutoffDate = asOfDate.AddDays(-inactiveDays);

        var query = await _repository.GetQueryableAsync();
        var staleIssues = query
            .Where(i => i.CompanyId == args.CompanyId &&
                        i.Status == IssueStatus.Replied &&
                        (i.LastModificationTime ?? i.CreationTime) <= cutoffDate)
            .ToList();

        var closedCount = 0;
        foreach (var issue in staleIssues)
        {
            issue.Resolve("Auto-closed due to inactivity");
            await _repository.UpdateAsync(issue);
            closedCount++;
        }

        _logger.LogInformation("IssueAutoCloseJob auto-closed {Count} inactive replied issues for company {CompanyId} as of {Date}",
            closedCount, args.CompanyId, asOfDate);
    }
}

public class IssueAutoCloseJobArgs
{
    public Guid CompanyId { get; set; }
    public Guid? TenantId { get; set; }
    public DateTime? AsOfDate { get; set; }
    /// <summary>
    /// Optional explicit inactivity override in days. When &lt;= 0 (default), resolves from
    /// per-company <see cref="SupportSettings.CloseIssueAfterDays"/> (disabling auto-close if configured
    /// as null/&lt;= 0, or falling back to 7 days if no settings record exists).
    /// </summary>
    public int InactiveDays { get; set; }
}
