using System;
using MyERP.Sales;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests.Sales;

/// <summary>When a scheduled statement of accounts is due (ERPNext process_statement_of_accounts).</summary>
public class CustomerStatementScheduleTests
{
    private static Customer NewCustomer(StatementFrequency? frequency = null, string? start = null)
    {
        var customer = new Customer(Guid.NewGuid(), Guid.NewGuid(), "Buyer") { Email = "buyer@example.com" };
        if (frequency.HasValue)
            customer.SetStatementSchedule(frequency, DateTime.Parse(start!));
        return customer;
    }

    [Fact]
    public void NothingIsDueUnlessOptedIn()
        => NewCustomer().GetDueStatementDate(new DateTime(2026, 3, 1)).ShouldBeNull();

    [Theory]
    [InlineData(StatementFrequency.Daily, "2026-01-01", "2026-01-05", "2026-01-05")]
    [InlineData(StatementFrequency.Weekly, "2026-01-01", "2026-01-14", "2026-01-08")]
    [InlineData(StatementFrequency.Biweekly, "2026-01-01", "2026-01-28", "2026-01-15")]
    [InlineData(StatementFrequency.Monthly, "2026-01-15", "2026-03-14", "2026-02-15")]
    [InlineData(StatementFrequency.Monthly, "2026-01-15", "2026-03-15", "2026-03-15")]
    [InlineData(StatementFrequency.Monthly, "2026-01-31", "2026-02-28", "2026-02-28")]
    [InlineData(StatementFrequency.Monthly, "2026-01-31", "2026-03-31", "2026-03-31")]
    [InlineData(StatementFrequency.Quarterly, "2025-11-30", "2026-02-27", "2025-11-30")]
    [InlineData(StatementFrequency.Quarterly, "2025-11-30", "2026-02-28", "2026-02-28")]
    public void DueDateIsTheLatestOneOnTheSchedule(StatementFrequency frequency, string start, string today, string expected)
        => NewCustomer(frequency, start).GetDueStatementDate(DateTime.Parse(today)).ShouldBe(DateTime.Parse(expected));

    [Fact]
    public void NothingIsDueBeforeTheStartDate()
        => NewCustomer(StatementFrequency.Daily, "2026-01-10").GetDueStatementDate(new DateTime(2026, 1, 9)).ShouldBeNull();

    [Fact]
    public void ASentStatementIsNotDueAgainUntilTheNextPeriod()
    {
        var customer = NewCustomer(StatementFrequency.Monthly, "2026-01-01");
        customer.LastStatementDate = new DateTime(2026, 1, 1);

        customer.GetDueStatementDate(new DateTime(2026, 1, 31)).ShouldBeNull();
        customer.GetDueStatementDate(new DateTime(2026, 2, 1)).ShouldBe(new DateTime(2026, 2, 1));
    }

    [Fact]
    public void TurningTheScheduleOffAndOnDoesNotRepeatAStatement()
    {
        var customer = NewCustomer(StatementFrequency.Monthly, "2026-01-01");
        customer.LastStatementDate = new DateTime(2026, 1, 1);

        customer.SetStatementSchedule(null, null);
        customer.StatementStartDate.ShouldBeNull();
        customer.SetStatementSchedule(StatementFrequency.Monthly, new DateTime(2026, 1, 1));

        customer.GetDueStatementDate(new DateTime(2026, 1, 2)).ShouldBeNull();
    }

    [Fact]
    public void OptingInNeedsAnEmailAddress()
    {
        var customer = NewCustomer();
        customer.Email = null;

        Should.Throw<BusinessException>(() => customer.SetStatementSchedule(StatementFrequency.Monthly, DateTime.Today))
            .Code.ShouldBe(MyERPDomainErrorCodes.RecipientEmailRequired);
    }
}
