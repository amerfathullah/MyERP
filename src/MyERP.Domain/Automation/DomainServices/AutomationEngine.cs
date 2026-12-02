using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MyERP.Automation.Entities;
using MyERP.Notification.Entities;
using MyERP.Projects.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;
using Volo.Abp.Emailing;

namespace MyERP.Automation.DomainServices;

/// <summary>
/// Evaluates automation rules against events and executes matching actions.
/// Called from domain event handlers when documents transition states.
/// </summary>
public class AutomationEngine : DomainService
{
    private readonly IRepository<AutomationRule, Guid> _ruleRepository;
    private readonly IRepository<AutomationExecutionLog, Guid> _logRepository;
    private readonly IRepository<AppNotification, Guid> _notificationRepository;

    public AutomationEngine(
        IRepository<AutomationRule, Guid> ruleRepository,
        IRepository<AutomationExecutionLog, Guid> logRepository,
        IRepository<AppNotification, Guid> notificationRepository)
    {
        _ruleRepository = ruleRepository;
        _logRepository = logRepository;
        _notificationRepository = notificationRepository;
    }

    /// <summary>
    /// Fire all matching rules for a given trigger + document context.
    /// </summary>
    public async Task<List<AutomationExecutionLog>> ExecuteAsync(
        AutomationTrigger trigger,
        string? documentType,
        Guid? documentId,
        Guid? companyId = null,
        Guid? tenantId = null,
        IDictionary<string, object>? contextData = null)
    {
        var rules = await GetMatchingRulesAsync(trigger, documentType, companyId);
        var results = new List<AutomationExecutionLog>();

        foreach (var rule in rules)
        {
            if (!EvaluateCondition(rule.ConditionExpression, contextData))
                continue;

            var log = new AutomationExecutionLog(GuidGenerator.Create(), rule.Id, tenantId)
            {
                SourceDocumentId = documentId,
                SourceDocumentType = documentType,
            };

            var sw = Stopwatch.StartNew();
            try
            {
                await ExecuteActionAsync(rule, documentId, documentType, tenantId, contextData);
                log.IsSuccess = true;
            }
            catch (Exception ex)
            {
                log.IsSuccess = false;
                log.ErrorMessage = ex.Message;
            }
            sw.Stop();
            log.ExecutionDurationMs = (int)sw.ElapsedMilliseconds;

            await _logRepository.InsertAsync(log);
            results.Add(log);
        }

        return results;
    }

    private async Task<List<AutomationRule>> GetMatchingRulesAsync(
        AutomationTrigger trigger, string? documentType, Guid? companyId)
    {
        var rules = await _ruleRepository.GetListAsync(
            r => r.IsActive && r.Trigger == trigger);

        return rules
            .Where(r => r.DocumentType == null || r.DocumentType == documentType)
            .Where(r => r.CompanyId == null || r.CompanyId == companyId)
            .OrderBy(r => r.Priority)
            .ToList();
    }

    private static bool EvaluateCondition(string? expression, IDictionary<string, object>? context)
    {
        if (string.IsNullOrWhiteSpace(expression) || context == null)
            return true; // No condition = always match

        // Simple expression evaluator: "Field > Value" or "Field == Value"
        var parts = expression.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return true;

        var field = parts[0];
        var op = parts[1];
        var expected = parts[2];

        if (!context.TryGetValue(field, out var actual))
            return false;

        return op switch
        {
            "==" => string.Equals(actual?.ToString(), expected, StringComparison.OrdinalIgnoreCase),
            "!=" => !string.Equals(actual?.ToString(), expected, StringComparison.OrdinalIgnoreCase),
            ">" when decimal.TryParse(actual?.ToString(), out var a) && decimal.TryParse(expected, out var b) => a > b,
            ">=" when decimal.TryParse(actual?.ToString(), out var a) && decimal.TryParse(expected, out var b) => a >= b,
            "<" when decimal.TryParse(actual?.ToString(), out var a) && decimal.TryParse(expected, out var b) => a < b,
            "<=" when decimal.TryParse(actual?.ToString(), out var a) && decimal.TryParse(expected, out var b) => a <= b,
            _ => true,
        };
    }

    private async Task ExecuteActionAsync(
        AutomationRule rule, Guid? documentId, string? documentType,
        Guid? tenantId, IDictionary<string, object>? contextData)
    {
        switch (rule.Action)
        {
            case AutomationAction.SendNotification:
                await ExecuteNotificationAsync(rule, documentId, documentType, tenantId, contextData);
                break;

            case AutomationAction.SendEmail:
                await ExecuteEmailAsync(rule, documentId, documentType, contextData);
                break;

            case AutomationAction.SubmitToLhdn:
                // Wired via dedicated EInvoice domain event handler
                break;

            case AutomationAction.CreateApprovalRequest:
                // Wired via ApprovalWorkflowManager event handler
                break;

            case AutomationAction.UpdateField:
                // Field update logic based on ActionConfig JSON
                break;

            case AutomationAction.CreateFollowUpTask:
                await ExecuteCreateFollowUpTaskAsync(rule, documentId, documentType, tenantId, contextData);
                break;

            case AutomationAction.PostToAccounting:
                // Wired via AccountingRuleEngine event handler
                break;
        }
    }

    private async Task ExecuteEmailAsync(
        AutomationRule rule, Guid? documentId, string? documentType,
        IDictionary<string, object>? contextData)
    {
        var emailSender = LazyServiceProvider?.LazyGetService<IEmailSender>();
        if (emailSender == null) return;

        var config = ParseActionConfig(rule.ActionConfig);
        var to = ResolveTemplate(
            GetConfigValue(config, "to")
            ?? GetConfigValue(config, "recipient")
            ?? GetContextString(contextData, "recipientEmail")
            ?? GetContextString(contextData, "email"),
            contextData);

        if (string.IsNullOrWhiteSpace(to)) return;

        var subject = ResolveTemplate(
            GetConfigValue(config, "subject") ?? $"[Automation] {rule.Name}",
            contextData);
        var body = ResolveTemplate(
            GetConfigValue(config, "body")
            ?? rule.Description
            ?? $"Rule '{rule.Name}' triggered for {documentType} ({documentId}).",
            contextData);

        await emailSender.SendAsync(to, subject, body);
    }

    private async Task ExecuteCreateFollowUpTaskAsync(
        AutomationRule rule, Guid? documentId, string? documentType,
        Guid? tenantId, IDictionary<string, object>? contextData)
    {
        var config = ParseActionConfig(rule.ActionConfig);
        var subject = ResolveTemplate(
            GetConfigValue(config, "subject") ?? $"Follow-up: {rule.Name}",
            contextData);
        var description = ResolveTemplate(
            GetConfigValue(config, "description")
            ?? rule.Description
            ?? $"Auto-created follow-up for {documentType} ({documentId}).",
            contextData);

        var projectIdRaw = GetConfigValue(config, "projectId") ?? GetContextString(contextData, "projectId");
        if (Guid.TryParse(projectIdRaw, out var projectId) && projectId != Guid.Empty)
        {
            var taskRepo = LazyServiceProvider?.LazyGetService<IRepository<ProjectTask, Guid>>();
            if (taskRepo != null)
            {
                var taskId = GuidGenerator.Create();
                var taskNumber = $"AUTO-{taskId.ToString("N")[..6].ToUpperInvariant()}";
                var task = new ProjectTask(taskId, projectId, taskNumber, subject)
                {
                    Description = description,
                };
                await taskRepo.InsertAsync(task);
                return;
            }
        }

        await ExecuteNotificationAsync(rule, documentId, documentType, tenantId, contextData);
    }

    private static Dictionary<string, string> ParseActionConfig(string? actionConfig)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(actionConfig)) return result;

        try
        {
            using var doc = JsonDocument.Parse(actionConfig);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                result[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                    ? prop.Value.GetString() ?? string.Empty
                    : prop.Value.GetRawText();
            }
        }
        catch (JsonException)
        {
            // Ignore malformed JSON config and fall back to contextData / defaults
        }

        return result;
    }

    private static string? GetConfigValue(Dictionary<string, string> config, string key)
        => config.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val) ? val : null;

    private static string? GetContextString(IDictionary<string, object>? contextData, string key)
    {
        if (contextData == null) return null;
        foreach (var kv in contextData)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) && kv.Value != null)
            {
                return kv.Value.ToString();
            }
        }
        return null;
    }

    private static string ResolveTemplate(string? template, IDictionary<string, object>? contextData)
    {
        if (string.IsNullOrWhiteSpace(template) || contextData == null) return template ?? string.Empty;
        var resolved = template;
        foreach (var kv in contextData)
        {
            if (kv.Value == null) continue;
            resolved = resolved.Replace($"{{{{{kv.Key}}}}}", kv.Value.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        return resolved;
    }

    private async Task ExecuteNotificationAsync(
        AutomationRule rule, Guid? documentId, string? documentType,
        Guid? tenantId, IDictionary<string, object>? contextData)
    {
        // Parse ActionConfig for notification settings
        var subject = $"[Automation] {rule.Name}";
        if (contextData?.TryGetValue("_userId", out var userIdObj) == true && userIdObj is Guid userId)
        {
            var notification = new AppNotification(GuidGenerator.Create(), userId, subject, tenantId)
            {
                Body = rule.Description ?? $"Rule '{rule.Name}' was triggered for {documentType}",
                Severity = Notification.NotificationSeverity.Info,
                SourceDocumentType = documentType,
                SourceDocumentId = documentId,
                ActionUrl = documentType != null && documentId != null
                    ? $"/{documentType.ToLower()}s/{documentId}"
                    : null,
            };
            await _notificationRepository.InsertAsync(notification);
        }
    }
}
