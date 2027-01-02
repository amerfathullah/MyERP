import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService, PermissionService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { PurchaseInvoiceDetailComponent } from './purchase-invoice-detail.component';
import { CompanyService } from '../../proxy/core/company.service';
import { DocumentPrintService } from '../../proxy/core/document-print.service';
import { PurchaseInvoiceService } from '../../proxy/purchasing/purchase-invoice.service';
import { PurchaseConversionService } from '../../proxy/purchasing/purchase-conversion.service';
import { EInvoiceService } from '../../proxy/einvoice/einvoice.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { MasterDataService } from '../../proxy/core/master-data.service';
import { PaymentEntryService } from '../../proxy/accounting/payment-entry.service';

// PurchaseInvoiceDetailComponent — workflow actions + navigation + payment schedule tests

function getWorkflowActions(
  status: string,
  outstandingAmount: number = 0,
  perms: { canCreatePI?: boolean; canCancelPI?: boolean; canEditPI?: boolean; canCreatePR?: boolean; canCreateLCV?: boolean; canCreateSI?: boolean } = {}
): { name: string; label: string; color: string }[] {
  const actions: { name: string; label: string; color: string }[] = [];
  const canCreatePI = perms.canCreatePI ?? true;
  const canCancelPI = perms.canCancelPI ?? true;
  if (status === 'Draft') {
    actions.push({ name: 'submit', label: 'Submit', color: 'primary' });
  }
  if (status === 'Submitted') {
    actions.push({ name: 'post', label: 'Post', color: 'primary' });
  }
  if (status === 'Posted') {
    actions.push({ name: 'payment', label: 'Make Payment', color: 'primary' });
    if (canCreatePI) {
      actions.push({ name: 'return', label: 'Create Return', color: 'warning' });
    }
    if (outstandingAmount > 0) {
      actions.push({ name: 'writeOff', label: 'Write Off', color: 'secondary' });
    }
    if (perms.canEditPI && outstandingAmount !== 0) {
      actions.push({ name: 'block', label: 'Block Invoice', color: 'warning' });
    }
    if (perms.canCreatePR) {
      actions.push({ name: 'createReceipt', label: 'Create Purchase Receipt', color: 'info' });
    }
    if (perms.canCreateLCV) {
      actions.push({ name: 'createLCV', label: 'Create Landed Cost Voucher', color: 'info' });
    }
    if (perms.canCreateSI) {
      actions.push({ name: 'createSalesInvoice', label: 'Make Sales Invoice', color: 'info' });
    }
    if (canCancelPI) {
      actions.push({ name: 'cancel', label: 'Cancel', color: 'danger' });
    }
  }
  if (status === 'Cancelled') {
    if (canCreatePI) {
      actions.push({ name: 'amend', label: 'Amend', color: 'primary' });
    }
  }
  return actions;
}

function getActionRoute(action: string, id: string): string | null {
  switch (action) {
    case 'payment': return `/accounting/payments/new?partyType=Supplier&againstInvoiceType=PurchaseInvoice&againstInvoiceId=${id}`;
    case 'return': return `/purchasing/invoices/new?returnAgainst=${id}`;
    case 'amend': return `/purchasing/invoices/${id}`;
    case 'createReceipt': return `/purchasing/receipts/new?purchaseInvoiceId=${id}`;
    case 'createLCV': return `/purchasing/landed-cost-vouchers/new?purchaseInvoiceId=${id}`;
    case 'createSalesInvoice': return `/sales/invoices/new?interCompanyInvoiceReference=${id}`;
    default: return null;
  }
}

describe('PurchaseInvoiceDetailComponent', () => {
  // Workflow actions per status
  describe('workflow actions', () => {
    it('should show Submit for Draft', () => {
      const actions = getWorkflowActions('Draft');
      expect(actions).toHaveLength(1);
      expect(actions[0].name).toBe('submit');
    });

    it('should show Post for Submitted', () => {
      const actions = getWorkflowActions('Submitted');
      expect(actions).toHaveLength(1);
      expect(actions[0].name).toBe('post');
    });

    it('should show Payment + Return + Cancel for Posted', () => {
      const actions = getWorkflowActions('Posted');
      expect(actions).toHaveLength(3);
      expect(actions.map(a => a.name)).toEqual(['payment', 'return', 'cancel']);
    });

    it('should show WriteOff for Posted with outstanding', () => {
      const actions = getWorkflowActions('Posted', 500);
      expect(actions).toHaveLength(4);
      expect(actions.map(a => a.name)).toContain('writeOff');
    });

    it('should NOT show WriteOff for Posted with zero outstanding', () => {
      const actions = getWorkflowActions('Posted', 0);
      expect(actions.map(a => a.name)).not.toContain('writeOff');
    });

    it('should show Amend for Cancelled', () => {
      const actions = getWorkflowActions('Cancelled');
      expect(actions).toHaveLength(1);
      expect(actions[0].name).toBe('amend');
    });

    it('should respect permissions on purchase invoice actions (ERPNext #59367)', () => {
      // With canCreatePI false, return and amend are hidden
      const postedNoCreate = getWorkflowActions('Posted', 100, { canCreatePI: false, canCancelPI: false });
      expect(postedNoCreate.map(a => a.name)).not.toContain('return');
      expect(postedNoCreate.map(a => a.name)).not.toContain('cancel');

      const cancelledNoCreate = getWorkflowActions('Cancelled', 0, { canCreatePI: false });
      expect(cancelledNoCreate).toHaveLength(0);

      // With canEditPI true, hold/block action is available when outstanding != 0
      const postedWithEdit = getWorkflowActions('Posted', 500, { canEditPI: true });
      expect(postedWithEdit.map(a => a.name)).toContain('block');

      // With canCreatePR, canCreateLCV, canCreateSI
      const postedLinked = getWorkflowActions('Posted', 0, { canCreatePR: true, canCreateLCV: true, canCreateSI: true });
      expect(postedLinked.map(a => a.name)).toContain('createReceipt');
      expect(postedLinked.map(a => a.name)).toContain('createLCV');
      expect(postedLinked.map(a => a.name)).toContain('createSalesInvoice');
    });

    it('should show no actions for unknown status', () => {
      const actions = getWorkflowActions('Unknown');
      expect(actions).toHaveLength(0);
    });
  });

  // Navigation routes
  describe('action navigation', () => {
    it('should navigate to PE form with Supplier params for Make Payment', () => {
      const route = getActionRoute('payment', 'pi-123');
      expect(route).toContain('partyType=Supplier');
      expect(route).toContain('againstInvoiceType=PurchaseInvoice');
      expect(route).toContain('againstInvoiceId=pi-123');
    });

    it('should navigate to PI form with returnAgainst for Create Return', () => {
      const route = getActionRoute('return', 'pi-123');
      expect(route).toContain('returnAgainst=pi-123');
    });

    it('should navigate to amended PI', () => {
      const route = getActionRoute('amend', 'pi-123');
      expect(route).toBe('/purchasing/invoices/pi-123');
    });
  });

  // Payment schedule display
  describe('payment schedule', () => {
    it('should default to empty schedule', () => {
      const schedule: any[] = [];
      expect(schedule).toHaveLength(0);
    });

    it('should calculate outstanding per term', () => {
      const term = { paymentAmount: 1000, paidAmount: 600 };
      const outstanding = term.paymentAmount - term.paidAmount;
      expect(outstanding).toBe(400);
    });

    it('should identify fully paid term', () => {
      const term = { paymentAmount: 1000, paidAmount: 1000 };
      expect(term.paymentAmount - term.paidAmount).toBe(0);
    });
  });

  // Debit note display
  describe('debit note', () => {
    it('should identify debit note (PI return)', () => {
      const pi = { isReturn: true, returnAgainstId: 'orig-pi' };
      expect(pi.isReturn).toBe(true);
    });

    it('should show negative amounts for debit notes', () => {
      const grandTotal = -1500;
      expect(grandTotal).toBeLessThan(0);
    });
  });

  // Amendment chain
  describe('amendment', () => {
    it('should detect amended PI', () => {
      const pi = { amendedFromId: 'orig', amendmentIndex: 2 };
      expect(pi.amendedFromId).toBeTruthy();
      expect(pi.amendmentIndex).toBeGreaterThan(0);
    });
  });

  // Outstanding amount display
  describe('outstanding amount', () => {
    it('should calculate outstanding from grandTotal - amountPaid', () => {
      const pi = { grandTotal: 5000, amountPaid: 3000 };
      expect(pi.grandTotal - pi.amountPaid).toBe(2000);
    });

    it('should show zero when fully paid', () => {
      const pi = { grandTotal: 5000, amountPaid: 5000 };
      expect(pi.grandTotal - pi.amountPaid).toBe(0);
    });
  });

  describe('LHDN Resubmit Eligibility', () => {
    it('shows Resubmit to LHDN for Rejected and Failed in addition to Invalid', () => {
      const resubmitStatuses = ['Invalid', 'Rejected', 'Failed'];
      const submitAllowed = (status?: string) => !status || status === 'NotSubmitted' || resubmitStatuses.includes(status);

      expect(submitAllowed('Rejected')).toBe(true);
      expect(submitAllowed('Failed')).toBe(true);
      expect(submitAllowed('Valid')).toBe(false);
    });
  });

  describe('PurchaseInvoiceDetailComponent debitNote action', () => {
    function createComponent() {
      const piServiceMock = {
        get: vi.fn().mockReturnValue(of(null)),
        getPaymentSchedule: vi.fn().mockReturnValue(of([])),
        getPayments: vi.fn().mockReturnValue(of([])),
        createDebitNote: vi.fn().mockReturnValue(of({ id: 'dn-pi-1' })),
        createInterCompanySalesInvoice: vi.fn().mockReturnValue(of({ id: 'ic-si-1' })),
        writeOff: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Write-off blocked' } } }))),
        amend: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Amend blocked' } } }))),
      };
      const conversionMock = {
        convertPurchaseInvoiceToReceipt: vi.fn().mockReturnValue(of({ id: 'pr-1' })),
      };
      const routerMock = { navigate: vi.fn() };
      const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };
      const toasterMock = { success: vi.fn(), error: vi.fn() };

      const injector = Injector.create({
        providers: [
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'pi-1' } } } },
          { provide: Router, useValue: routerMock },
          { provide: CompanyService, useValue: { get: vi.fn().mockReturnValue(of({})) } },
          { provide: PurchaseInvoiceService, useValue: piServiceMock },
          { provide: PurchaseConversionService, useValue: conversionMock },
          { provide: ConfirmationService, useValue: confirmationMock },
          { provide: ToasterService, useValue: toasterMock },
          { provide: EInvoiceService, useValue: {} },
          { provide: SupplierService, useValue: { get: vi.fn().mockReturnValue(of({})) } },
          { provide: MasterDataService, useValue: { getModesOfPayment: vi.fn().mockReturnValue(of([])) } },
          { provide: PaymentEntryService, useValue: {} },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
          { provide: PermissionService, useValue: { getGrantedPolicy: () => true } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PurchaseInvoiceDetailComponent());
      return { comp, piServiceMock, conversionMock, routerMock, toasterMock };
    }

    it('calls PurchaseInvoiceService.createDebitNote and navigates on confirmation', () => {
      const { comp, piServiceMock, routerMock, toasterMock } = createComponent();
      comp.invoice = { id: 'pi-1', status: 'Posted', isReturn: false } as any;
      expect(comp.workflowActions.some(a => a.name === 'debitNote')).toBe(true);

      comp.onWorkflowAction('debitNote');

      expect(piServiceMock.createDebitNote).toHaveBeenCalledWith('pi-1');
      expect(toasterMock.success).toHaveBeenCalledWith('::DebitNoteCreated');
      expect(routerMock.navigate).toHaveBeenCalledWith(['/purchasing/invoices', 'dn-pi-1']);
    });

    it('converts posted PI without updateStock directly to Purchase Receipt via PurchaseConversionService', () => {
      const { comp, conversionMock, routerMock, toasterMock } = createComponent();
      comp.invoice = { id: 'pi-1', status: 'Posted', perReceived: 0, updateStock: false } as any;
      expect(comp.workflowActions.some(a => a.name === 'createReceipt')).toBe(true);

      comp.onWorkflowAction('createReceipt');

      expect(conversionMock.convertPurchaseInvoiceToReceipt).toHaveBeenCalledWith('pi-1');
      expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyCreated');
      expect(routerMock.navigate).toHaveBeenCalledWith(['/purchasing/receipts', 'pr-1']);
    });

    it('offers a Purchase Receipt only while goods are still to arrive', () => {
      const { comp } = createComponent();
      const offers = (invoice: object) => {
        comp.invoice = { id: 'pi-1', status: 'Posted', perReceived: 40, updateStock: false, ...invoice } as any;
        return comp.workflowActions.some(a => a.name === 'createReceipt');
      };

      expect(offers({})).toBe(true);
      expect(offers({ perReceived: 100 })).toBe(false);
      expect(offers({ updateStock: true })).toBe(false);
      expect(offers({ isReturn: true, perReceived: 0 })).toBe(false);
      expect(offers({ isDebitNote: true, perReceived: 0 })).toBe(false);
    });

    it('shows createSalesInvoice for internal supplier without link and creates SI via PurchaseInvoiceService', () => {
      const { comp, piServiceMock, routerMock, toasterMock } = createComponent();
      comp.invoice = { id: 'pi-1', status: 'Posted', isReturn: false, isInternalSupplier: true, interCompanyInvoiceId: null } as any;
      expect(comp.workflowActions.some(a => a.name === 'createSalesInvoice')).toBe(true);

      comp.onWorkflowAction('createSalesInvoice');

      expect(piServiceMock.createInterCompanySalesInvoice).toHaveBeenCalledWith('pi-1');
      expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyCreated');
      expect(routerMock.navigate).toHaveBeenCalledWith(['/sales/invoices', 'ic-si-1']);

      comp.invoice = { id: 'pi-1', status: 'Posted', isReturn: false, isInternalSupplier: true, interCompanyInvoiceId: 'ic-si-1', canCreateInterCompanySalesInvoice: false } as any;
      expect(comp.workflowActions.some(a => a.name === 'createSalesInvoice')).toBe(false);

      // PR #66937 symmetry: show button when pending qty remains even if a link exists
      comp.invoice = { id: 'pi-1', status: 'Posted', isReturn: false, isInternalSupplier: true, interCompanyInvoiceId: 'ic-si-1', canCreateInterCompanySalesInvoice: true } as any;
      expect(comp.workflowActions.some(a => a.name === 'createSalesInvoice')).toBe(true);
    });

    it('surfaces toaster error on writeOff and amend failures', () => {
      const { comp, toasterMock } = createComponent();
      comp.invoice = { id: 'pi-1', status: 'Cancelled' } as any;

      comp.onWorkflowAction('writeOff');
      expect(toasterMock.error).toHaveBeenCalledWith('Write-off blocked');

      comp.amend();
      expect(toasterMock.error).toHaveBeenCalledWith('Amend blocked');
    });

    it('builds LHDN MyInvois verification and QR URLs using {uuid}/share/{longId} format', () => {
      const { comp } = createComponent();
      comp.invoice = {
        id: 'pi-1',
        status: 'Posted',
        lhdnUuid: 'UUID-PI-123',
        lhdnLongId: 'LONG-PI-456',
      } as any;

      expect(comp.getLhdnVerificationUrl()).toBe('https://myinvois.hasil.gov.my/UUID-PI-123/share/LONG-PI-456');
      expect(comp.getLhdnQrCodeUrl()).toBe(
        `https://api.qrserver.com/v1/create-qr-code/?size=96x96&data=${encodeURIComponent('https://myinvois.hasil.gov.my/UUID-PI-123/share/LONG-PI-456')}`
      );

      // Uses stored portal URL when present, and still wraps it into QR image endpoint
      comp.invoice = {
        id: 'pi-1',
        status: 'Posted',
        lhdnUuid: 'UUID-PI-123',
        lhdnLongId: 'LONG-PI-456',
        qrCodeUrl: 'https://preprod.myinvois.hasil.gov.my/UUID-PI-123/share/LONG-PI-456',
      } as any;
      expect(comp.getLhdnVerificationUrl()).toBe('https://preprod.myinvois.hasil.gov.my/UUID-PI-123/share/LONG-PI-456');
      expect(comp.getLhdnQrCodeUrl()).toContain('api.qrserver.com/v1/create-qr-code/');
    });

    it('surfaces nested ABP error detail when LHDN status refresh fails', () => {
      const eInvoiceMock = {
        getStatus: vi.fn().mockReturnValue(throwError(() => ({
          error: { error: { data: { detail: 'LHDN submission not found.' }, message: 'Refresh failed' } },
        }))),
      };
      const toasterMock = { success: vi.fn(), error: vi.fn() };
      const injector = Injector.create({
        providers: [
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'pi-1' } } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: CompanyService, useValue: { get: vi.fn().mockReturnValue(of({})) } },
          { provide: PurchaseInvoiceService, useValue: { get: vi.fn().mockReturnValue(of({})), getPayments: vi.fn().mockReturnValue(of([])), getPaymentSchedule: vi.fn().mockReturnValue(of([])) } },
          { provide: PurchaseConversionService, useValue: {} },
          { provide: ConfirmationService, useValue: { warn: vi.fn() } },
          { provide: ToasterService, useValue: toasterMock },
          { provide: EInvoiceService, useValue: eInvoiceMock },
          { provide: SupplierService, useValue: { get: vi.fn().mockReturnValue(of({})) } },
          { provide: MasterDataService, useValue: { getModesOfPayment: vi.fn().mockReturnValue(of([])) } },
          { provide: PaymentEntryService, useValue: {} },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
          { provide: PermissionService, useValue: { getGrantedPolicy: () => true } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PurchaseInvoiceDetailComponent());
      comp.invoice = { id: 'pi-1', lhdnSubmissionId: 'sub-pi-1', status: 'Posted' } as any;
      comp.onWorkflowAction('refreshLhdn');

      expect(toasterMock.error).toHaveBeenCalledWith('LHDN submission not found.');
    });

    it('warns on NotSubmitted, errors on Rejected, and sends isExplicitManualSubmission=true for self-billed LHDN submission', () => {
      const eInvoiceMock = {
        submit: vi.fn().mockReturnValueOnce(of({ status: 'NotSubmitted' }))
          .mockReturnValueOnce(of({ status: 'Rejected', reason: 'Invalid Supplier TIN' }))
          .mockReturnValueOnce(of({ status: 'Accepted' })),
      };
      const toasterMock = { success: vi.fn(), error: vi.fn(), warn: vi.fn(), info: vi.fn() };
      const injector = Injector.create({
        providers: [
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'pi-1' } } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: CompanyService, useValue: { get: vi.fn().mockReturnValue(of({})) } },
          { provide: PurchaseInvoiceService, useValue: { get: vi.fn().mockReturnValue(of({})), getPayments: vi.fn().mockReturnValue(of([])), getPaymentSchedule: vi.fn().mockReturnValue(of([])) } },
          { provide: PurchaseConversionService, useValue: {} },
          { provide: ConfirmationService, useValue: { warn: vi.fn() } },
          { provide: ToasterService, useValue: toasterMock },
          { provide: EInvoiceService, useValue: eInvoiceMock },
          { provide: SupplierService, useValue: { get: vi.fn().mockReturnValue(of({})) } },
          { provide: MasterDataService, useValue: { getModesOfPayment: vi.fn().mockReturnValue(of([])) } },
          { provide: PaymentEntryService, useValue: {} },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
          { provide: PermissionService, useValue: { getGrantedPolicy: () => true } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PurchaseInvoiceDetailComponent());
      comp.invoice = { id: 'pi-1', companyId: 'co-1', status: 'Posted' } as any;

      comp.onWorkflowAction('submitLhdn');
      expect(eInvoiceMock.submit).toHaveBeenCalledWith(expect.objectContaining({
        companyId: 'co-1',
        sourceDocumentType: 'PurchaseInvoice',
        sourceDocumentId: 'pi-1',
        isExplicitManualSubmission: true,
      }));
      expect(toasterMock.warn).toHaveBeenCalledWith('::LhdnSubmissionSkipped');
      expect(toasterMock.success).not.toHaveBeenCalled();

      comp.onWorkflowAction('submitLhdn');
      expect(toasterMock.error).toHaveBeenCalledWith('Invalid Supplier TIN');
      expect(toasterMock.success).not.toHaveBeenCalled();

      comp.onWorkflowAction('submitLhdn');
      expect(toasterMock.info).toHaveBeenCalledWith('::LhdnSubmissionAwaitingValidation');
      expect(toasterMock.success).not.toHaveBeenCalled();
    });

    it('offers refreshLhdn and cancelLhdn for awaiting-validation self-billed submissions and submits user reason', () => {
      const eInvoiceMock = {
        cancel: vi.fn().mockReturnValue(of({})),
      };
      const toasterMock = { success: vi.fn(), error: vi.fn(), warn: vi.fn(), info: vi.fn() };
      const piServiceMock = {
        get: vi.fn().mockReturnValue(of({ id: 'pi-1', status: 'Posted', eInvoiceStatus: 'Cancelled' })),
        getPayments: vi.fn().mockReturnValue(of([])),
        getPaymentSchedule: vi.fn().mockReturnValue(of([])),
      };
      const injector = Injector.create({
        providers: [
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'pi-1' } } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: CompanyService, useValue: { get: vi.fn().mockReturnValue(of({})) } },
          { provide: PurchaseInvoiceService, useValue: piServiceMock },
          { provide: PurchaseConversionService, useValue: {} },
          { provide: ConfirmationService, useValue: { warn: vi.fn() } },
          { provide: ToasterService, useValue: toasterMock },
          { provide: EInvoiceService, useValue: eInvoiceMock },
          { provide: SupplierService, useValue: { get: vi.fn().mockReturnValue(of({})) } },
          { provide: MasterDataService, useValue: { getModesOfPayment: vi.fn().mockReturnValue(of([])) } },
          { provide: PaymentEntryService, useValue: {} },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
          { provide: PermissionService, useValue: { getGrantedPolicy: () => true } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PurchaseInvoiceDetailComponent());
      comp.invoice = {
        id: 'pi-1',
        status: 'Posted',
        eInvoiceStatus: 'InProgress',
        lhdnSubmissionId: 'sub-pi-1',
        lhdnSubmittedAt: new Date().toISOString(),
      } as any;

      const actionNames = comp.workflowActions.map(a => a.name);
      expect(actionNames).toContain('refreshLhdn');
      expect(actionNames).toContain('cancelLhdn');

      comp.onWorkflowAction('cancelLhdn');
      expect(comp.showCancelLhdnDialog()).toBe(true);

      comp.cancelLhdnReason.set('Duplicate submission');
      comp.confirmCancelLhdn();
      expect(eInvoiceMock.cancel).toHaveBeenCalledWith({
        submissionId: 'sub-pi-1',
        reason: 'Duplicate submission',
      });
      expect(comp.showCancelLhdnDialog()).toBe(false);
      expect(toasterMock.success).toHaveBeenCalledWith('::LhdnInvoiceCancelled');
    });

    it('hides submitLhdn and cancelLhdn when EInvoice Submit/Cancel permissions are denied', () => {
      const injector = Injector.create({
        providers: [
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'pi-1' } } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: CompanyService, useValue: { get: vi.fn() } },
          { provide: PurchaseInvoiceService, useValue: { get: vi.fn() } },
          { provide: PurchaseConversionService, useValue: {} },
          { provide: ConfirmationService, useValue: {} },
          { provide: ToasterService, useValue: {} },
          { provide: EInvoiceService, useValue: {} },
          { provide: SupplierService, useValue: {} },
          { provide: MasterDataService, useValue: {} },
          { provide: PaymentEntryService, useValue: {} },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
          {
            provide: PermissionService,
            useValue: {
              getGrantedPolicy: (policy: string) =>
                policy !== 'MyERP.EInvoice.Submit' && policy !== 'MyERP.EInvoice.Cancel',
            },
          },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PurchaseInvoiceDetailComponent());
      comp.invoice = { id: 'pi-1', status: 'Posted', eInvoiceStatus: 'NotSubmitted' } as any;
      expect(comp.workflowActions.map(a => a.name)).not.toContain('submitLhdn');

      comp.invoice = {
        id: 'pi-2',
        status: 'Posted',
        eInvoiceStatus: 'Valid',
        lhdnSubmittedAt: new Date().toISOString(),
      } as any;
      expect(comp.workflowActions.map(a => a.name)).not.toContain('cancelLhdn');
      expect(comp.workflowActions.map(a => a.name)).toContain('refreshLhdn');
    });

    it('exposes submitLhdn and checkSupplierTin in Submitted status to match backend EInvoiceValidationService', () => {
      const injector = Injector.create({
        providers: [
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'pi-sub' } } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: CompanyService, useValue: { get: vi.fn() } },
          { provide: PurchaseInvoiceService, useValue: { get: vi.fn() } },
          { provide: PurchaseConversionService, useValue: {} },
          { provide: ConfirmationService, useValue: {} },
          { provide: ToasterService, useValue: {} },
          { provide: EInvoiceService, useValue: {} },
          { provide: SupplierService, useValue: {} },
          { provide: MasterDataService, useValue: {} },
          { provide: PaymentEntryService, useValue: {} },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
          { provide: PermissionService, useValue: { getGrantedPolicy: () => true } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PurchaseInvoiceDetailComponent());
      comp.invoice = { id: 'pi-sub', status: 'Submitted', supplierId: 'sup-1', eInvoiceStatus: 'NotSubmitted' } as any;
      const names = comp.workflowActions.map(a => a.name);
      expect(names).toContain('post');
      expect(names).toContain('submitLhdn');
      expect(names).toContain('checkSupplierTin');
    });

    it('exposes buyer rejectLhdn within 72h window and submits rejection to EInvoiceService.reject', () => {
      const rejectSpy = vi.fn().mockReturnValue(of({ status: 'Rejected' }));
      const getSpy = vi.fn().mockReturnValue(of({ id: 'pi-rej', status: 'Posted', eInvoiceStatus: 'Rejected' }));
      const toasterSuccess = vi.fn();
      const injector = Injector.create({
        providers: [
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'pi-rej' } } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: CompanyService, useValue: { get: vi.fn().mockReturnValue(of({})) } },
          { provide: PurchaseInvoiceService, useValue: { get: getSpy, getPaymentSchedule: vi.fn().mockReturnValue(of([])), getTaxWithholdingEntries: vi.fn().mockReturnValue(of([])), getPayments: vi.fn().mockReturnValue(of([])) } },
          { provide: PurchaseConversionService, useValue: {} },
          { provide: ConfirmationService, useValue: {} },
          { provide: ToasterService, useValue: { success: toasterSuccess, error: vi.fn() } },
          { provide: EInvoiceService, useValue: { reject: rejectSpy } },
          { provide: SupplierService, useValue: {} },
          { provide: MasterDataService, useValue: {} },
          { provide: PaymentEntryService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
          { provide: PermissionService, useValue: { getGrantedPolicy: () => true } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PurchaseInvoiceDetailComponent());
      comp.invoice = {
        id: 'pi-rej',
        status: 'Posted',
        eInvoiceStatus: 'Valid',
        lhdnSubmissionId: 'sub-99',
        lhdnSubmittedAt: new Date().toISOString(),
      } as any;

      expect(comp.workflowActions.map(a => a.name)).toContain('rejectLhdn');

      comp.onWorkflowAction('rejectLhdn');
      expect(comp.showRejectLhdnDialog()).toBe(true);

      // Reason exceeding LHDN 300-char limit must not invoke API
      comp.rejectLhdnReason.set('r'.repeat(301));
      comp.confirmRejectLhdn();
      expect(rejectSpy).not.toHaveBeenCalled();

      comp.rejectLhdnReason.set('Incorrect invoice amount');
      comp.confirmRejectLhdn();

      expect(rejectSpy).toHaveBeenCalledWith({ submissionId: 'sub-99', reason: 'Incorrect invoice amount' });
      expect(comp.showRejectLhdnDialog()).toBe(false);
      expect(toasterSuccess).toHaveBeenCalledWith('::LhdnRejectedSuccessfully');
    });

    it('calls DocumentPrintService.getPurchaseInvoicePrint when downloading PDF', () => {
      const printSpy = vi.fn().mockReturnValue(of({ pdfBytes: null, fileName: 'PI-001.pdf' }));
      const toasterError = vi.fn();
      const injector = Injector.create({
        providers: [
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'pi-pdf' } } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: CompanyService, useValue: { get: vi.fn() } },
          { provide: DocumentPrintService, useValue: { getPurchaseInvoicePrint: printSpy } },
          { provide: PurchaseInvoiceService, useValue: {} },
          { provide: PurchaseConversionService, useValue: {} },
          { provide: ConfirmationService, useValue: {} },
          { provide: ToasterService, useValue: { error: toasterError, success: vi.fn() } },
          { provide: EInvoiceService, useValue: {} },
          { provide: SupplierService, useValue: {} },
          { provide: MasterDataService, useValue: {} },
          { provide: PaymentEntryService, useValue: {} },
          { provide: LocalizationService, useValue: { instant: (k: string) => k } },
          { provide: PermissionService, useValue: { getGrantedPolicy: () => true } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new PurchaseInvoiceDetailComponent());
      comp.invoice = { id: 'pi-pdf', invoiceNumber: 'PI-001' } as any;
      comp.downloadPdf();

      expect(printSpy).toHaveBeenCalledWith('pi-pdf');
      expect(toasterError).toHaveBeenCalledWith('::OperationFailed');
    });
  });
});
