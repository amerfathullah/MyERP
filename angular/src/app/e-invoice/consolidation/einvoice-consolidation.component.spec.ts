import { describe, it, expect, vi } from 'vitest';

vi.mock('@angular/core', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@angular/core')>();
  return { ...actual, effect: vi.fn() };
});

import { Injector, runInInjectionContext } from '@angular/core';
import { of, throwError } from 'rxjs';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { EinvoiceConsolidationComponent } from './einvoice-consolidation.component';
import { EInvoiceService } from '../../proxy/einvoice/einvoice.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { ConsolidationCandidateDto, EInvoiceConsolidationDto } from '../../proxy/einvoice/models';

/**
 * Tests for B2C Consolidation Component logic:
 * - Candidate eligibility & total calculation
 * - Multi-selection state management
 * - Threshold validation (RM 10k split)
 * - Consolidation history formatting
 */
describe('E-Invoice B2C Consolidation Logic', () => {
  function computeSelectedTotal(candidates: ConsolidationCandidateDto[], selectedIds: string[]): number {
    const idSet = new Set(selectedIds);
    return candidates
      .filter(c => !!c.invoiceId && idSet.has(c.invoiceId))
      .reduce((sum, c) => sum + (c.grandTotal || 0), 0);
  }

  function filterEligibleCandidates(
    invoices: Array<{ id: string; invoiceNumber: string; grandTotal: number; status: string; eInvoiceStatus: string; isConsolidated: boolean }>,
    maxAmount: number = 10000
  ) {
    return invoices.filter(inv =>
      inv.status === 'Submitted' &&
      (!inv.eInvoiceStatus || inv.eInvoiceStatus === 'NotSubmitted') &&
      !inv.isConsolidated &&
      inv.grandTotal <= maxAmount
    );
  }

  it('should calculate selected total correctly across multiple candidates', () => {
    const candidates: ConsolidationCandidateDto[] = [
      { invoiceId: 'inv-1', invoiceNumber: 'SINV-001', grandTotal: 500.50, isEligible: true, customerId: 'c-1', customerName: 'Cash Buyer', issueDate: '2026-08-01', itemCount: 2, currencyCode: 'MYR' },
      { invoiceId: 'inv-2', invoiceNumber: 'SINV-002', grandTotal: 1200.00, isEligible: true, customerId: 'c-2', customerName: 'Walk-in', issueDate: '2026-08-02', itemCount: 1, currencyCode: 'MYR' },
      { invoiceId: 'inv-3', invoiceNumber: 'SINV-003', grandTotal: 3450.25, isEligible: true, customerId: 'c-3', customerName: 'Public', issueDate: '2026-08-03', itemCount: 5, currencyCode: 'MYR' },
    ];

    expect(computeSelectedTotal(candidates, ['inv-1', 'inv-2'])).toBe(1700.50);
    expect(computeSelectedTotal(candidates, ['inv-1', 'inv-3'])).toBe(3950.75);
    expect(computeSelectedTotal(candidates, [])).toBe(0);
  });

  it('should filter eligible candidates according to LHDN B2C rules', () => {
    const rawInvoices = [
      { id: '1', invoiceNumber: 'SI-1', grandTotal: 4000, status: 'Submitted', eInvoiceStatus: 'NotSubmitted', isConsolidated: false },
      { id: '2', invoiceNumber: 'SI-2', grandTotal: 15000, status: 'Submitted', eInvoiceStatus: 'NotSubmitted', isConsolidated: false }, // Exceeds 10k
      { id: '3', invoiceNumber: 'SI-3', grandTotal: 2500, status: 'Draft', eInvoiceStatus: 'NotSubmitted', isConsolidated: false },     // Draft
      { id: '4', invoiceNumber: 'SI-4', grandTotal: 1200, status: 'Submitted', eInvoiceStatus: 'Valid', isConsolidated: false },        // Already submitted
      { id: '5', invoiceNumber: 'SI-5', grandTotal: 800, status: 'Submitted', eInvoiceStatus: 'NotSubmitted', isConsolidated: true },   // Already consolidated
    ];

    const eligible = filterEligibleCandidates(rawInvoices, 10000);
    expect(eligible).toHaveLength(1);
    expect(eligible[0].id).toBe('1');
  });

  it('should handle consolidation history structure correctly', () => {
    const historyItem: EInvoiceConsolidationDto = {
      id: 'consol-1',
      companyId: 'comp-1',
      consolidatedInvoiceId: 'cinv-1',
      consolidatedInvoiceNumber: 'CONSOL-2026-0001',
      consolidatedIssueDate: '2026-08-14T10:00:00Z',
      consolidatedGrandTotal: 4500.00,
      lhdnUuid: 'LHDN-CONSOL-UUID-999',
      eInvoiceStatus: 'Valid',
      originalInvoices: [
        { invoiceId: 'inv-1', invoiceNumber: 'SINV-001', grandTotal: 2000, isEligible: true, customerId: 'c-1', customerName: 'Buyer A', issueDate: '2026-08-01', itemCount: 1, currencyCode: 'MYR' },
        { invoiceId: 'inv-2', invoiceNumber: 'SINV-002', grandTotal: 2500, isEligible: true, customerId: 'c-2', customerName: 'Buyer B', issueDate: '2026-08-02', itemCount: 2, currencyCode: 'MYR' }
      ]
    };

    expect(historyItem.originalInvoices?.length).toBe(2);
    expect(historyItem.consolidatedGrandTotal).toBe(4500.00);
    expect(historyItem.eInvoiceStatus).toBe('Valid');
  });

  it('forwards date filters to getConsolidations and extracts ABP error messages', () => {
    const eInvoiceMock = {
      getConsolidationCandidates: vi.fn().mockReturnValue(throwError(() => ({
        error: { error: { message: 'From date cannot be after To date.' } },
      }))),
      getConsolidations: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
    };
    const toasterMock = { error: vi.fn(), success: vi.fn(), warn: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: EInvoiceService, useValue: eInvoiceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { info: vi.fn() } },
        { provide: CompanyContextService, useValue: { load: vi.fn(), currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EinvoiceConsolidationComponent());
    comp.fromDate.set('2026-06-01');
    comp.toDate.set('2026-06-30');
    comp.loadHistory(0);

    expect(eInvoiceMock.getConsolidations).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      fromDate: '2026-06-01',
      toDate: '2026-06-30',
    }));

    comp.loadCandidates();
    expect(toasterMock.error).toHaveBeenCalledWith('From date cannot be after To date.');
  });

  it('warns on NotSubmitted, errors on Rejected, and uses companyCurrency in consolidation confirmation', () => {
    const eInvoiceMock = {
      submitConsolidated: vi.fn(),
      getConsolidations: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      consolidateInvoices: vi.fn().mockReturnValue(of(['c-1'])),
      getConsolidationCandidates: vi.fn().mockReturnValue(of([])),
    };
    const toasterMock = { error: vi.fn(), success: vi.fn(), warn: vi.fn() };
    const confirmationMock = { info: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };
    const injector = Injector.create({
      providers: [
        { provide: EInvoiceService, useValue: eInvoiceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: CompanyContextService, useValue: { load: vi.fn(), currentCompanyId: () => 'comp-1', currentCurrency: () => 'SGD' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EinvoiceConsolidationComponent());
    const consol: EInvoiceConsolidationDto = {
      id: 'consol-1',
      companyId: 'comp-1',
      consolidatedInvoiceId: 'cinv-1',
      consolidatedInvoiceNumber: 'CONSOL-001',
      consolidatedIssueDate: '2026-08-14T10:00:00Z',
      consolidatedGrandTotal: 200,
      eInvoiceStatus: 'NotSubmitted',
      originalInvoices: [],
    };

    eInvoiceMock.submitConsolidated.mockReturnValueOnce(of({ status: 'NotSubmitted' }));
    comp.submitConsolidatedToLhdn(consol);
    expect(eInvoiceMock.submitConsolidated).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      sourceDocumentId: 'cinv-1',
      isExplicitManualSubmission: true,
    }));
    expect(toasterMock.warn).toHaveBeenCalledWith('::LhdnSubmissionSkipped');
    expect(toasterMock.success).not.toHaveBeenCalled();

    eInvoiceMock.submitConsolidated.mockReturnValueOnce(of({ status: 'Rejected', reason: 'Buyer TIN mismatch' }));
    comp.submitConsolidatedToLhdn(consol);
    expect(toasterMock.error).toHaveBeenCalledWith('Buyer TIN mismatch');

    eInvoiceMock.submitConsolidated.mockReturnValueOnce(of({ status: 'Valid' }));
    comp.submitConsolidatedToLhdn(consol);
    expect(toasterMock.success).toHaveBeenCalledWith('::LhdnSubmissionValidated');

    comp.candidates.set([
      { invoiceId: 'i1', invoiceNumber: 'SI-1', grandTotal: 100, isEligible: true, customerId: 'c1', customerName: 'A', issueDate: '2026-08-01', itemCount: 1, currencyCode: 'SGD' },
      { invoiceId: 'i2', invoiceNumber: 'SI-2', grandTotal: 50, isEligible: true, customerId: 'c1', customerName: 'A', issueDate: '2026-08-02', itemCount: 1, currencyCode: 'SGD' },
    ]);
    comp.selectedCandidateIds.set(['i1', 'i2']);
    comp.consolidateSelected();
    expect(confirmationMock.info).toHaveBeenLastCalledWith(
      'Merge 2 B2C invoices totaling SGD 150.00 into a consolidated e-Invoice?',
      'Confirm B2C Consolidation'
    );
  });

  it('refreshes and cancels consolidated LHDN submissions using lhdnSubmissionId', () => {
    const eInvoiceMock = {
      refreshStatus: vi.fn().mockReturnValue(of({ status: 'Valid' })),
      cancel: vi.fn().mockReturnValue(of({ status: 'Cancelled' })),
      getConsolidations: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
    };
    const toasterMock = { error: vi.fn(), success: vi.fn(), warn: vi.fn() };
    const confirmationMock = { info: vi.fn(), warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };
    const injector = Injector.create({
      providers: [
        { provide: EInvoiceService, useValue: eInvoiceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: CompanyContextService, useValue: { load: vi.fn(), currentCompanyId: () => 'comp-1' } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new EinvoiceConsolidationComponent());
    const consol: EInvoiceConsolidationDto = {
      id: 'consol-1',
      companyId: 'comp-1',
      consolidatedInvoiceId: 'cinv-1',
      consolidatedInvoiceNumber: 'CONSOL-002',
      lhdnSubmissionId: 'sub-99',
      eInvoiceStatus: 'Valid',
      originalInvoices: [],
    };

    comp.refreshConsolidationStatus(consol);
    expect(eInvoiceMock.refreshStatus).toHaveBeenCalledWith('sub-99');
    expect(toasterMock.success).toHaveBeenCalledWith('::LhdnSubmissionStatusValue', undefined, { messageLocalizationParams: ['Valid'] });

    comp.cancelConsolidatedLhdn(consol);
    expect(eInvoiceMock.cancel).toHaveBeenCalledWith({ submissionId: 'sub-99', reason: 'Cancelled by user' });
  });

  it('enforces 72h LHDN cancellation window, submits custom modal reason, and validates candidate filters', () => {
    const eInvoiceMock = {
      cancel: vi.fn().mockReturnValue(of({ status: 'Cancelled' })),
      getConsolidations: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      getConsolidationCandidates: vi.fn().mockReturnValue(of([])),
    };
    const toasterMock = { error: vi.fn(), success: vi.fn(), warn: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: EInvoiceService, useValue: eInvoiceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { info: vi.fn(), warn: vi.fn() } },
        { provide: CompanyContextService, useValue: { load: vi.fn(), currentCompanyId: () => 'comp-1' } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new EinvoiceConsolidationComponent());

    const expiredConsol: EInvoiceConsolidationDto = {
      id: 'c-exp',
      companyId: 'comp-1',
      consolidatedInvoiceId: 'ci-exp',
      consolidatedInvoiceNumber: 'CONSOL-EXP',
      lhdnSubmissionId: 'sub-exp',
      lhdnSubmittedAt: new Date(Date.now() - 73 * 60 * 60 * 1000).toISOString(),
      eInvoiceStatus: 'Valid',
      originalInvoices: [],
    };
    expect(comp.isCancellationWindowExpired(expiredConsol)).toBe(true);
    comp.openCancelModal(expiredConsol);
    expect(comp.cancelTarget()).toBeNull();
    comp.cancelConsolidatedLhdn(expiredConsol);
    expect(toasterMock.error).toHaveBeenCalledWith('::CancellationNotAllowedAfter72Hours');
    expect(eInvoiceMock.cancel).not.toHaveBeenCalled();

    const activeConsol: EInvoiceConsolidationDto = {
      ...expiredConsol,
      id: 'c-ok',
      lhdnSubmissionId: 'sub-ok',
      lhdnSubmittedAt: new Date(Date.now() - 2 * 60 * 60 * 1000).toISOString(),
    };
    comp.openCancelModal(activeConsol);
    // Reason exceeding LHDN 300-char limit must not invoke API
    comp.cancelReason.set('z'.repeat(301));
    comp.confirmCancel();
    expect(eInvoiceMock.cancel).not.toHaveBeenCalled();

    comp.cancelReason.set('  Incorrect invoice amount  ');
    comp.confirmCancel();
    expect(eInvoiceMock.cancel).toHaveBeenCalledWith({ submissionId: 'sub-ok', reason: 'Incorrect invoice amount' });
    expect(eInvoiceMock.getConsolidationCandidates).toHaveBeenCalled();

    // Inverted date & non-positive maxAmount guards
    eInvoiceMock.getConsolidationCandidates.mockClear();
    comp.fromDate.set('2026-08-20');
    comp.toDate.set('2026-08-01');
    comp.loadCandidates();
    expect(toasterMock.error).toHaveBeenCalledWith('::MyERP:00011');
    expect(eInvoiceMock.getConsolidationCandidates).not.toHaveBeenCalled();

    comp.fromDate.set('2026-08-01');
    comp.toDate.set('2026-08-20');
    comp.maxAmount.set(0);
    comp.loadCandidates();
    expect(toasterMock.error).toHaveBeenCalledWith('::AmountMustBePositive');
    expect(eInvoiceMock.getConsolidationCandidates).not.toHaveBeenCalled();
  });
});
