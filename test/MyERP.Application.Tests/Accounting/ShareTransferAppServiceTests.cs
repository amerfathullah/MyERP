using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Shared;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Accounting;

public abstract class ShareTransferAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private readonly IShareTransferAppService _transferAppService;
    private readonly IShareholderAppService _shareholderAppService;
    private readonly IShareTypeAppService _shareTypeAppService;
    private readonly IRepository<Company, Guid> _companyRepo;
    private readonly IRepository<Account, Guid> _accountRepo;
    private readonly IRepository<FiscalYear, Guid> _fyRepo;
    private readonly IRepository<DocumentSeries, Guid> _seriesRepo;

    protected ShareTransferAppServiceTests()
    {
        _transferAppService = GetRequiredService<IShareTransferAppService>();
        _shareholderAppService = GetRequiredService<IShareholderAppService>();
        _shareTypeAppService = GetRequiredService<IShareTypeAppService>();
        _companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        _accountRepo = GetRequiredService<IRepository<Account, Guid>>();
        _fyRepo = GetRequiredService<IRepository<FiscalYear, Guid>>();
        _seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
    }

    [Fact]
    public async Task Issue_Purchase_CreateJournalEntry_OverlapGuard_And_Filters_EndToEnd()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var company = await _companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Share Equity Co") { CurrencyCode = "MYR" }, autoSave: true);
            var bankAcc = await _accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "1010-SH", "Share Bank", AccountType.Asset) { AccountSubType = AccountSubType.BankAccount }, autoSave: true);
            var equityAcc = await _accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "3010-SH", "Share Capital", AccountType.Equity), autoSave: true);
            await _fyRepo.InsertAsync(new FiscalYear(Guid.NewGuid(), company.Id, "FY-SH-2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31)), autoSave: true);
            await _seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "JournalEntry", "JournalEntry", "JE-SH-"), autoSave: true);

            var shareType = await _shareTypeAppService.CreateAsync(new CreateUpdateShareTypeDto { Title = "Ordinary" });
            var founder = await _shareholderAppService.CreateAsync(new CreateUpdateShareholderDto { CompanyId = company.Id, Title = "Founder One" });

            // 1. Issue shares 20..50 (31 shares @ 10 = 310)
            var issue = await _transferAppService.CreateAsync(new CreateUpdateShareTransferDto
            {
                CompanyId = company.Id,
                TransferType = ShareTransferType.Issue,
                Date = new DateTime(2026, 6, 1),
                ToShareholderId = founder.Id,
                ShareTypeId = shareType.Id,
                FromNo = 20,
                ToNo = 50,
                Rate = 10m,
                EquityOrLiabilityAccountId = equityAcc.Id,
                AssetAccountId = bankAcc.Id,
                Remarks = "Seed round",
            });

            // Draft cannot generate JE
            await Should.ThrowAsync<BusinessException>(() => _transferAppService.CreateJournalEntryAsync(issue.Id));

            var submittedIssue = await _transferAppService.SubmitAsync(issue.Id);
            submittedIssue.Status.ShouldBe((int)DocumentStatus.Submitted);
            submittedIssue.ToFolioNo.ShouldNotBeNullOrWhiteSpace();

            // Create Journal Entry for Issue -> Dr Asset 310 / Cr Equity 310
            var issueJe = await _transferAppService.CreateJournalEntryAsync(issue.Id);
            issueJe.ReferenceType.ShouldBe("ShareTransfer");
            issueJe.ReferenceId.ShouldBe(issue.Id);
            issueJe.Lines.Count.ShouldBe(2);
            var issueDebit = issueJe.Lines.Single(l => l.AccountId == bankAcc.Id);
            issueDebit.IsDebit.ShouldBeTrue();
            issueDebit.Amount.ShouldBe(310m);
            var issueCredit = issueJe.Lines.Single(l => l.AccountId == equityAcc.Id);
            issueCredit.IsDebit.ShouldBeFalse();
            issueCredit.Amount.ShouldBe(310m);

            // 2. Interior overlap double-issue [1..100] wrapping [20..50] must fail
            var overlapDraft = await _transferAppService.CreateAsync(new CreateUpdateShareTransferDto
            {
                CompanyId = company.Id,
                TransferType = ShareTransferType.Issue,
                Date = new DateTime(2026, 6, 2),
                ToShareholderId = founder.Id,
                ShareTypeId = shareType.Id,
                FromNo = 1,
                ToNo = 100,
                Rate = 10m,
                EquityOrLiabilityAccountId = equityAcc.Id,
                AssetAccountId = bankAcc.Id,
            });
            var overlapEx = await Should.ThrowAsync<BusinessException>(() => _transferAppService.SubmitAsync(overlapDraft.Id));
            overlapEx.Code.ShouldBe(MyERPDomainErrorCodes.ShareTransferSharesAlreadyExist);
            await _transferAppService.DeleteAsync(overlapDraft.Id);

            // 3. Purchase (buyback) shares 20..29 (10 shares @ 12 = 120) -> Dr Equity 120 / Cr Asset 120
            var buyback = await _transferAppService.CreateAsync(new CreateUpdateShareTransferDto
            {
                CompanyId = company.Id,
                TransferType = ShareTransferType.Purchase,
                Date = new DateTime(2026, 6, 10),
                FromShareholderId = founder.Id,
                ShareTypeId = shareType.Id,
                FromNo = 20,
                ToNo = 29,
                Rate = 12m,
                EquityOrLiabilityAccountId = equityAcc.Id,
                AssetAccountId = bankAcc.Id,
                Remarks = "Partial buyback",
            });
            await _transferAppService.SubmitAsync(buyback.Id);

            var buybackJe = await _transferAppService.CreateJournalEntryAsync(buyback.Id);
            var buybackDebit = buybackJe.Lines.Single(l => l.AccountId == equityAcc.Id);
            buybackDebit.IsDebit.ShouldBeTrue();
            buybackDebit.Amount.ShouldBe(120m);
            var buybackCredit = buybackJe.Lines.Single(l => l.AccountId == bankAcc.Id);
            buybackCredit.IsDebit.ShouldBeFalse();
            buybackCredit.Amount.ShouldBe(120m);

            // 4. Filter list by Status and Remarks/Type
            var filtered = await _transferAppService.GetListAsync(new CompanyFilteredPagedRequestDto
            {
                CompanyId = company.Id,
                Status = "Submitted",
                Filter = "buyback",
            });
            filtered.TotalCount.ShouldBe(1);
            filtered.Items[0].Id.ShouldBe(buyback.Id);
        });
    }
}
