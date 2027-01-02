import { Injector, runInInjectionContext } from '@angular/core';
import { LocalizationService, PermissionService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { EInvoiceListComponent } from './einvoice-list.component';
import { EInvoiceService } from '../proxy/einvoice/einvoice.service';
import { CompanyContextService } from '../shared/services/company-context.service';

describe('EInvoiceListComponent', () => {
  function createComponent(options?: { cancelError?: boolean }) {
    const initialItem = {
      id: 'sub-1',
      sourceDocumentType: 'SalesInvoice',
      sourceDocumentId: 'si-1',
      status: 'Valid',
      documentUuid: 'UUID-1234',
    };
    const cancelledItem = { ...initialItem, status: 'Cancelled' };

    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [initialItem], totalCount: 1 })),
      getStatus: vi.fn(),
      cancel: options?.cancelError
        ? vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: '72h window expired' } } })))
        : vi.fn().mockReturnValue(of(cancelledItem)),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: EInvoiceService, useValue: serviceMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EInvoiceListComponent());
    comp.ngOnInit();
    return { comp, serviceMock, toasterMock, initialItem };
  }

  it('requires non-empty cancellation reason before calling cancel API', () => {
    const { comp, serviceMock, initialItem } = createComponent();
    comp.openCancelModal(initialItem as any);
    comp.cancelReason.set('   ');

    comp.confirmCancel();

    expect(serviceMock.cancel).not.toHaveBeenCalled();
  });

  it('submits trimmed LHDN cancellation reason and updates submission status', () => {
    const { comp, serviceMock, toasterMock, initialItem } = createComponent();
    comp.openCancelModal(initialItem as any);
    comp.cancelReason.set('  Wrong buyer details  ');

    comp.confirmCancel();

    expect(serviceMock.cancel).toHaveBeenCalledWith({
      submissionId: 'sub-1',
      reason: 'Wrong buyer details',
    });
    expect(comp.cancelTarget()).toBeNull();
    expect(comp.items()[0].status).toBe('Cancelled');
    expect(toasterMock.success).toHaveBeenCalled();
  });

  it('surfaces backend error and stops spinner when cancellation fails', () => {
    const { comp, toasterMock, initialItem } = createComponent({ cancelError: true });
    comp.openCancelModal(initialItem as any);
    comp.cancelReason.set('Duplicate submission');

    comp.confirmCancel();

    expect(comp.isCancelling()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('72h window expired');
  });

  it('disables cancellation once submission exceeds LHDN 72-hour window', () => {
    const { comp } = createComponent();
    const expiredAt = new Date(Date.now() - 73 * 60 * 60 * 1000).toISOString();
    const withinWindowAt = new Date(Date.now() - 10 * 60 * 60 * 1000).toISOString();

    expect(comp.isCancellationWindowExpired({ id: '1', status: 'Valid', submittedAt: expiredAt } as any)).toBe(true);
    expect(comp.isCancellationWindowExpired({ id: '2', status: 'Valid', submittedAt: withinWindowAt } as any)).toBe(false);
    expect(comp.isCancellationWindowExpired({ id: '3', status: 'Valid' } as any)).toBe(false);

    comp.openCancelModal({ id: '1', status: 'Valid', submittedAt: expiredAt } as any);
    expect(comp.cancelTarget()).toBeNull();
  });

  it('scopes submissions to active company and extracts ABP detail error on refreshStatus', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'sub-a', companyId: 'comp-a', status: 'Valid' },
          { id: 'sub-b', companyId: 'comp-b', status: 'Invalid' },
          { id: 'sub-c', companyId: 'comp-a', status: 'InProgress' },
        ],
        totalCount: 3,
      })),
      getStatus: vi.fn().mockReturnValue(throwError(() => ({
        error: { error: { data: { detail: 'LHDN token expired' }, message: 'Failed' } },
      }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: EInvoiceService, useValue: serviceMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-a' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EInvoiceListComponent());
    comp.ngOnInit();

    expect(comp.filtered().map(i => i.id)).toEqual(['sub-a', 'sub-c']);
    expect(comp.scopedTotalCount()).toBe(2);
    expect(comp.awaitingCount()).toBe(1);
    expect(comp.validCount()).toBe(1);
    expect(comp.invalidCount()).toBe(0);

    comp.refreshStatus({ id: 'sub-a' } as any);
    expect(toasterMock.error).toHaveBeenCalledWith('LHDN token expired');
  });

  it('surfaces nested ABP data.reason error when refreshStatus fails', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      getStatus: vi.fn().mockReturnValue(throwError(() => ({
        error: { error: { data: { reason: 'MyInvois rate limit exceeded' }, message: 'Failed' } },
      }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: EInvoiceService, useValue: serviceMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EInvoiceListComponent());
    comp.refreshStatus({ id: 'sub-a' } as any);

    expect(toasterMock.error).toHaveBeenCalledWith('MyInvois rate limit exceeded');
    expect(comp.refreshingId()).toBeNull();
  });

  it('prevents duplicate in-flight refreshStatus calls for the same submission', () => {
    const { comp, serviceMock } = createComponent();
    serviceMock.getStatus.mockReturnValue(of({ id: 'sub-1', status: 'Valid' }));

    comp.refreshingId.set('sub-1');
    comp.refreshStatus({ id: 'sub-1' } as any);
    expect(serviceMock.getStatus).not.toHaveBeenCalled();

    comp.refreshingId.set(null);
    comp.refreshStatus({ id: 'sub-1' } as any);
    expect(serviceMock.getStatus).toHaveBeenCalledWith('sub-1');
    expect(comp.refreshingId()).toBeNull();
  });

  it('includes Rejected filter, counts Invalid/Rejected/Failed in invalidCount, builds source routes, and respects Cancel permission', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: '1', sourceDocumentType: 'SalesInvoice', sourceDocumentId: 'si-1', status: 'Invalid' },
          { id: '2', sourceDocumentType: 'PurchaseInvoice', sourceDocumentId: 'pi-1', status: 'Rejected' },
          { id: '3', sourceDocumentType: 'SalesInvoice', sourceDocumentId: 'si-2', status: 'Failed' },
          { id: '4', sourceDocumentType: 'Other', sourceDocumentId: 'x-1', status: 'Valid' },
        ],
        totalCount: 4,
      })),
      getStatus: vi.fn(),
    };
    const injector = Injector.create({
      providers: [
        { provide: EInvoiceService, useValue: serviceMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: PermissionService, useValue: { getGrantedPolicy: (p: string) => p !== 'MyERP.EInvoice.Cancel' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EInvoiceListComponent());
    comp.ngOnInit();

    expect(comp.statuses).toContain('Rejected');
    expect(comp.invalidCount()).toBe(3);
    comp.setFilter('Rejected');
    expect(comp.filtered().map(i => i.id)).toEqual(['2']);
    expect(comp.getSourceDocumentRoute({ sourceDocumentType: 'SalesInvoice', sourceDocumentId: 'si-1' } as any))
      .toEqual(['/sales/invoices', 'si-1']);
    expect(comp.getSourceDocumentRoute({ sourceDocumentType: 'PurchaseInvoice', sourceDocumentId: 'pi-1' } as any))
      .toEqual(['/purchasing/invoices', 'pi-1']);
    expect(comp.getSourceDocumentRoute({ sourceDocumentType: 'Other', sourceDocumentId: 'x-1' } as any))
      .toBeNull();
    expect(comp.canCancelEInvoice()).toBe(false);
  });

  it('passes company/status/filter to getList, formats detail RawResponse JSON, and submits buyer rejection', () => {
    const initial = {
      id: 'sub-pi-1',
      companyId: 'co-1',
      sourceDocumentType: 'PurchaseInvoice',
      sourceDocumentId: 'pi-1',
      sourceDocumentNumber: 'PI-0001',
      status: 'Valid',
      rawResponse: '{"status":"Valid"}',
    };
    const rejected = { ...initial, status: 'Rejected', reason: 'Wrong price' };
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [initial], totalCount: 1 })),
      reject: vi.fn().mockReturnValue(of(rejected)),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: EInvoiceService, useValue: serviceMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EInvoiceListComponent());
    comp.ngOnInit();
    comp.searchTerm.set('PI-0001');
    comp.onSearch();

    expect(serviceMock.getList).toHaveBeenLastCalledWith(expect.objectContaining({
      companyId: 'co-1',
      filter: 'PI-0001',
      skipCount: 0,
    }));

    comp.openDetailModal(initial as any);
    expect(comp.detailTarget()?.id).toBe('sub-pi-1');
    expect(comp.formatRawResponse(initial.rawResponse)).toContain('"status": "Valid"');

    comp.openRejectModal(initial as any);
    comp.rejectReason.set('  Wrong price  ');
    comp.confirmReject();

    expect(serviceMock.reject).toHaveBeenCalledWith({ submissionId: 'sub-pi-1', reason: 'Wrong price' });
    expect(comp.items()[0].status).toBe('Rejected');
    expect(toasterMock.success).toHaveBeenCalledWith('::LhdnRejectedSuccessfully');
  });

  it('loads LHDN portal recent documents and rejects inbound document by UUID', () => {
    const portalDoc = {
      uuid: 'UUID-INBOUND-1',
      internalId: 'SUP-INV-1',
      direction: 'Received',
      status: 'Valid',
      issuerName: 'Vendor Sdn Bhd',
      totalPayableAmount: 530,
    };
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      getRecentDocuments: vi.fn().mockReturnValue(of({ isSuccess: true, totalCount: 1, documents: [portalDoc] })),
      rejectDocumentByUuid: vi.fn().mockReturnValue(of({ uuid: 'UUID-INBOUND-1', status: 'Rejected' })),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: EInvoiceService, useValue: serviceMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EInvoiceListComponent());
    comp.switchTab('portal');
    expect(serviceMock.getRecentDocuments).toHaveBeenCalledWith(expect.objectContaining({ direction: 'Received' }));
    expect(comp.portalDocs()).toHaveLength(1);

    comp.openPortalRejectModal(portalDoc as any);
    comp.rejectReason.set('Duplicate supplier billing');
    comp.confirmReject();

    expect(serviceMock.rejectDocumentByUuid).toHaveBeenCalledWith({
      documentUuid: 'UUID-INBOUND-1',
      reason: 'Duplicate supplier billing',
    });
    expect(comp.portalDocs()[0].status).toBe('Rejected');
    expect(toasterMock.success).toHaveBeenCalledWith('::LhdnRejectedSuccessfully');
  });

  it('fetches raw LHDN document JSON and opens detail modal', () => {
    const portalDoc = {
      uuid: 'UUID-RAW-1',
      internalId: 'INV-RAW-1',
      direction: 'Received',
      status: 'Valid',
      issuerName: 'Vendor Sdn Bhd',
    };
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      getDocumentRaw: vi.fn().mockReturnValue(of({
        isSuccess: true,
        uuid: 'UUID-RAW-1',
        longId: 'LONG-1',
        internalId: 'INV-RAW-1',
        status: 'Valid',
        document: '{"_D":"urn:oasis"}',
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: EInvoiceService, useValue: serviceMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EInvoiceListComponent());
    comp.viewRawDocument(portalDoc as any);

    expect(serviceMock.getDocumentRaw).toHaveBeenCalledWith('UUID-RAW-1');
    expect(comp.detailTarget()?.documentUuid).toBe('UUID-RAW-1');
    expect(comp.detailTarget()?.rawResponse).toContain('urn:oasis');
    expect(comp.loadingRawUuid()).toBeNull();
  });

  it('uses searchDocuments API when date range, documentType, or UUID filter is set on Portal tab', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      getRecentDocuments: vi.fn().mockReturnValue(of({ isSuccess: true, totalCount: 0, documents: [] })),
      searchDocuments: vi.fn().mockReturnValue(of({
        isSuccess: true,
        totalCount: 1,
        documents: [{ uuid: 'UUID-HIST-1', internalId: 'SI-0001', direction: 'Sent', status: 'Valid' }],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: EInvoiceService, useValue: serviceMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EInvoiceListComponent());
    comp.portalDirection.set('Sent');
    comp.portalDocumentType.set('01');
    comp.portalFromDate.set('2026-01-01');
    comp.portalToDate.set('2026-01-31');
    comp.loadPortalDocuments();

    expect(serviceMock.searchDocuments).toHaveBeenCalledWith(expect.objectContaining({
      direction: 'Sent',
      documentType: '01',
      submissionDateFrom: '2026-01-01T00:00:00Z',
      submissionDateTo: '2026-01-31T23:59:59Z',
    }));
    expect(serviceMock.getRecentDocuments).not.toHaveBeenCalled();
    expect(comp.portalDocs().map(d => d.uuid)).toEqual(['UUID-HIST-1']);
  });

  it('fetches LHDN per-step validation details inside submission detail modal', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      getDocumentDetails: vi.fn().mockReturnValue(of({
        isSuccess: true,
        uuid: 'UUID-ERR-1',
        status: 'Invalid',
        documentStatusReason: 'Taxpayer check failed',
        validationSteps: [
          { name: 'Structure Validator', status: 'Valid', errorMessage: null },
          { name: 'Taxpayer Validator', status: 'Invalid', errorMessage: 'Invalid TIN' },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: EInvoiceService, useValue: serviceMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EInvoiceListComponent());
    comp.openDetailModal({ id: 'sub-1', documentUuid: 'UUID-ERR-1', status: 'Invalid' } as any);
    comp.loadValidationDetails('UUID-ERR-1');

    expect(serviceMock.getDocumentDetails).toHaveBeenCalledWith('UUID-ERR-1');
    expect(comp.detailValidationSteps()).toHaveLength(2);
    expect(comp.detailValidationSteps()[1].errorMessage).toBe('Invalid TIN');
    expect(comp.detailTarget()?.reason).toBe('Taxpayer check failed');
    expect(comp.loadingDetails()).toBe(false);
  });

  it('switches to Notifications tab and fetches LHDN notifications with filters', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      getNotifications: vi.fn().mockReturnValue(of({
        isSuccess: true,
        hasNext: false,
        notifications: [
          { notificationId: 'N-1', typeName: 'Document Validated', notificationSubject: 'Validated', status: 'delivered' },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: EInvoiceService, useValue: serviceMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EInvoiceListComponent());
    comp.notifType.set('3');
    comp.notifStatus.set('delivered');
    comp.notifFromDate.set('2026-02-01');
    comp.switchTab('notifications');

    expect(comp.activeTab()).toBe('notifications');
    expect(serviceMock.getNotifications).toHaveBeenCalledWith(expect.objectContaining({
      type: '3',
      status: 'delivered',
      dateFrom: '2026-02-01T00:00:00Z',
    }));
    expect(comp.notifications()).toHaveLength(1);
    expect(comp.notifications()[0].notificationId).toBe('N-1');
    expect(comp.notifLoading()).toBe(false);
  });

  it('blocks cancel and reject reasons exceeding LHDN 300-character limit', () => {
    const { comp, serviceMock, initialItem } = createComponent();
    const rejectSpy = vi.fn();
    (serviceMock as any).reject = rejectSpy;

    comp.openCancelModal(initialItem as any);
    comp.cancelReason.set('a'.repeat(301));
    comp.confirmCancel();
    expect(serviceMock.cancel).not.toHaveBeenCalled();

    comp.openRejectModal(initialItem as any);
    comp.rejectReason.set('b'.repeat(301));
    comp.confirmReject();
    expect(rejectSpy).not.toHaveBeenCalled();
  });

  it('blocks portal buyer rejection after 72-hour LHDN window', () => {
    const { comp } = createComponent();
    const expiredDoc = {
      uuid: 'UUID-OLD-1',
      direction: 'Received',
      status: 'Valid',
      dateTimeReceived: new Date(Date.now() - 73 * 60 * 60 * 1000).toISOString(),
    } as any;
    const recentDoc = {
      uuid: 'UUID-NEW-1',
      direction: 'Received',
      status: 'Valid',
      dateTimeReceived: new Date(Date.now() - 10 * 60 * 60 * 1000).toISOString(),
    } as any;

    expect(comp.isPortalRejectionWindowExpired(expiredDoc)).toBe(true);
    expect(comp.isPortalRejectionWindowExpired(recentDoc)).toBe(false);

    comp.openPortalRejectModal(expiredDoc);
    expect(comp.rejectTarget()).toBeNull();

    comp.openPortalRejectModal(recentDoc);
    expect(comp.rejectPortalUuid()).toBe('UUID-NEW-1');
  });
});
