import { Component, inject, OnDestroy, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ActivatedRoute, Router } from '@angular/router';
import { QualityInspectionService } from '../../proxy/inventory/quality-inspection.service';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import type { Observable, Subscription } from 'rxjs';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { DocumentWorkflowComponent, WorkflowAction } from '../../shared/components/document-workflow/document-workflow.component';
import { PurchaseReceiptService } from '../../proxy/purchasing/purchase-receipt.service';
import { PurchaseConversionService } from '../../proxy/purchasing/purchase-conversion.service';
import type { PurchaseReceiptDto } from '../../proxy/purchasing/models';
import { extractAbpErrorMessage, extractAbpErrorOrNull } from '../../shared/utils/abp-error.util';

import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { VoucherLedgerComponent } from '../../shared/components/voucher-ledger/voucher-ledger.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { PurchaseReceiptPrintLayoutComponent } from '../../shared/components/pr-print-layout/pr-print-layout.component';
import { CompanyService } from '../../proxy/core/company.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { shortId } from '../../shared/utils/short-id.util';

@Component({
  selector: 'app-purchase-receipt-detail',
  standalone: true,
  imports: [
    BreadcrumbComponent, CommonModule, DocumentWorkflowComponent, LoadingOverlayComponent, PageModule, LocalizationPipe, ActivityLogComponent, VoucherLedgerComponent, PurchaseReceiptPrintLayoutComponent, DocumentConnectionsComponent],
  templateUrl: './purchase-receipt-detail.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./purchase-receipt-detail.component.scss'],
})
export class PurchaseReceiptDetailComponent implements OnInit, OnDestroy {
  private loadSub?: Subscription;
  private routeSub?: Subscription;
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private service = inject(PurchaseReceiptService);
  private conversionService = inject(PurchaseConversionService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);
  private companyService = inject(CompanyService);
  private qiService = inject(QualityInspectionService);
  private warehouseService = inject(WarehouseService);
  private companyContext = inject(CompanyContextService);

  receipt: PurchaseReceiptDto | null = null;
  companyData = { name: '', tin: '', sst: '', address: '' };
  itemColumns = ['description', 'quantity', 'unitPrice', 'taxAmount', 'lineTotal'];

  // Item rows may carry their own warehouse (putaway split); resolve ids to names for display.
  private warehouseNames: Record<string, string> = {};
  warehouseName(id: string): string { return this.warehouseNames[id] ?? shortId(id) + '…'; }

  // QI status tracking per item
  qiStatus = signal<Record<string, { status: string; inspectionNumber?: string }>>({});
  qiLoading = signal(false);

  get workflowActions(): WorkflowAction[] {
    if (!this.receipt) return [];
    const actions: WorkflowAction[] = [];
    if (this.receipt.status === 'Draft') {
      actions.push({ name: 'edit', label: '::Edit', icon: 'edit', color: 'secondary' });
      actions.push({ name: 'submit', label: '::Submit', icon: 'paper-plane', color: 'primary' });
    }
    if (this.receipt.status === 'Submitted') {
      if ((this.receipt.perBilled ?? 0) < 100) {
        actions.push({
          name: 'invoice',
          label: this.receipt.isReturn ? '::CreateDebitNote' : '::MakeInvoice',
          icon: 'file-invoice',
          color: 'info',
        });
      }
      if (!this.receipt.isReturn) {
        actions.push({ name: 'createLCV', label: '::CreateLandedCostVoucher', icon: 'coins', color: 'secondary' });
        actions.push({ name: 'return', label: '::CreateReturn', icon: 'rotate-left', color: 'warning' });
        const hasRejectedLeft = this.receipt.hasRejectedQtyToReturn !== undefined
          ? this.receipt.hasRejectedQtyToReturn
          : (this.receipt.items ?? []).some(i => (i.rejectedQty ?? 0) > 0);
        if (hasRejectedLeft) {
          actions.push({ name: 'returnRejected', label: '::ReturnRejectedQty', icon: 'rotate-left', color: 'danger' });
        }
      }
      actions.push({ name: 'close', label: '::Close', icon: 'lock', color: 'warning' });
      actions.push({ name: 'cancel', label: '::Cancel', icon: 'ban', color: 'danger' });
    }
    if (this.receipt.status === 'Closed') {
      actions.push({ name: 'reopen', label: '::Reopen', icon: 'lock-open', color: 'primary' });
    }
    if (this.receipt.status === 'Cancelled') {
      actions.push({ name: 'amend', label: '::Amend', icon: 'file-circle-plus', color: 'success' });
    }
    return actions;
  }

  ngOnInit(): void {
    if (this.route.paramMap) {
      this.routeSub = this.route.paramMap.subscribe(params => {
        const id = params.get('id');
        if (id) this.loadReceipt(id);
      });
    } else {
      const id = this.route.snapshot?.paramMap?.get('id');
      if (id) this.loadReceipt(id);
    }
    this.loadCompanyData();
    const cid = this.receipt?.companyId || this.companyContext.currentCompanyId() || undefined;
    this.warehouseService.getList({ companyId: cid, skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe({
      next: res => (res.items ?? []).forEach((w: any) => this.warehouseNames[w.id] = w.name),
      error: (err: any) => this.handleError(err),
    });
  }

  ngOnDestroy(): void {
    this.routeSub?.unsubscribe();
    this.loadSub?.unsubscribe();
  }

  private loadReceipt(id: string): void {
    this.qiStatus.set({});
    // Never leave the previous document, or a late response for it, under the new URL
    this.loadSub?.unsubscribe();
    this.receipt = null;
    this.loadSub = this.service.get(id).subscribe({
      next: (r) => {
        this.receipt = r;
        if (r.status !== 'Draft') {
          this.loadQiStatus(r);
        }
      },
      error: (err: any) => this.handleError(err),
    });
  }

  private loadQiStatus(receipt: PurchaseReceiptDto): void {
    const itemIds = (receipt.items ?? []).map((i: any) => i.itemId).filter(Boolean);
    if (itemIds.length === 0) return;
    this.qiLoading.set(true);
    const companyId = receipt.companyId || this.companyContext.currentCompanyId() || undefined;
    this.qiService.getList({ companyId, maxResultCount: 100, skipCount: 0 } as any).subscribe({
      next: (res: any) => {
        const items = res?.items ?? res ?? [];
        const map: Record<string, { status: string; inspectionNumber?: string }> = {};
        for (const qi of items) {
          if (itemIds.includes(qi.itemId)) {
            map[qi.itemId] = { status: qi.status === 1 ? 'Accepted' : qi.status === 2 ? 'Rejected' : 'Pending', inspectionNumber: qi.inspectionNumber };
          }
        }
        this.qiStatus.set(map);
        this.qiLoading.set(false);
      },
      error: (err: any) => {
        this.qiLoading.set(false);
        this.handleError(err);
      }
    });
  }

  getQiStatusForItem(itemId: string): { status: string; inspectionNumber?: string } | null {
    return this.qiStatus()[itemId] ?? null;
  }

  printDocument(): void {
    window.print();
  }

  private loadCompanyData(): void {
    this.companyService.getList({ maxResultCount: 200, skipCount: 0, sorting: '' }).subscribe({
      next: (res: any) => {
        const companies = res.items || [];
        if (companies?.length > 0) {
          const c = companies[0];
          this.companyData = {
            name: c.name || c.companyName || '',
            tin: c.tin || '',
            sst: c.sstRegistrationNumber || '',
            address: c.address || '',
          };
        }
      },
      error: (err: any) => this.handleError(err),
    });
  }

  onWorkflowAction(action: string): void {
    const id = this.receipt!.id!;
    switch (action) {
      case 'edit':
        this.router.navigate(['/purchasing/receipts', id, 'edit']);
        break;
      case 'submit':
        this.runAction(this.service.submit(id), '::SuccessfullySubmitted', '::SubmitFailed');
        break;
      case 'invoice':
        this.conversionService.convertPurchaseReceiptToInvoice(id).subscribe({
          next: (inv) => this.router.navigate(['/purchasing/invoices', inv.id]),
          error: (err: any) => this.handleError(err),
        });
        break;
      case 'createLCV':
        this.router.navigate(['/inventory/landed-costs/new'], {
          queryParams: { purchaseReceiptId: id },
        });
        break;
      case 'cancel':
        this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe((status) => {
          if (status === Confirmation.Status.confirm) {
            this.runAction(this.service.cancel(id), '::SuccessfullyCancelled', '::CancelFailed');
          }
        });
        break;
      case 'amend':
        this.service.amend(id).subscribe({
          next: (amended) => this.router.navigate(['/purchasing/receipts', amended.id]),
          error: (err: any) => this.handleError(err),
        });
        break;
      case 'return':
      case 'returnRejected':
        this.confirmation.warn('::ReturnConfirmation', '::AreYouSure').subscribe((status) => {
          if (status === Confirmation.Status.confirm) {
            this.conversionService.makePurchaseReceiptReturn(id, action === 'returnRejected').subscribe({
              next: (ret) => {
                this.toaster.success('::ReturnCreated');
                this.router.navigate(['/purchasing/receipts', ret.id]);
              },
              error: (err: any) => this.handleError(err),
            });
          }
        });
        break;
      case 'close':
        this.service.close(id).subscribe({
          next: () => this.reloadAfterAction(),
          error: (err: any) => this.handleError(err),
        });
        break;
      case 'reopen':
        this.service.reopen(id).subscribe({
          next: () => this.reloadAfterAction(),
          error: (err: any) => this.handleError(err),
        });
        break;
    }
  }

  /** Reloads only once the action is done, so the page never shows the status from before it. */
  private runAction(request: Observable<unknown>, done: string, failed: string): void {
    request.subscribe({
      next: () => {
        this.toaster.success(done);
        this.reloadAfterAction();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, failed)),
    });
  }

  private reloadAfterAction(): void {
    this.service.get(this.receipt!.id!).subscribe({
      next: (r) => { this.receipt = r; },
      error: (err: any) => this.handleError(err),
    });
  }

  private handleError(err: any): void {
    const reason = extractAbpErrorOrNull(err);
    this.toaster.error(reason || '::OperationFailed');
  }
}
