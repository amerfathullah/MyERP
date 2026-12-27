import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { FormsModule } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ConfirmationService, Confirmation, ToasterService } from '@abp/ng.theme.shared';
import { MaterialRequestStore } from '../store/material-request.store';
import { MaterialRequestService } from '../../proxy/purchasing/material-request.service';
import { PurchaseConversionService } from '../../proxy/purchasing/purchase-conversion.service';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { DocumentWorkflowComponent, WorkflowAction } from '../../shared/components/document-workflow/document-workflow.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import type { MaterialRequestDto, MrFulfillmentStatusDto } from '../../proxy/purchasing/dtos/models';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';

@Component({
  selector: 'app-material-request-detail',
  standalone: true,
  imports: [BreadcrumbComponent, CommonModule, RouterModule, FormsModule, PageModule, LocalizationPipe, LoadingOverlayComponent, ActivityLogComponent, DocumentWorkflowComponent, DocumentConnectionsComponent],
  templateUrl: './material-request-detail.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./material-request-detail.component.scss'],
})
export class MaterialRequestDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private purchaseConversionService = inject(PurchaseConversionService);
  readonly store = inject(MaterialRequestStore);
  private service = inject(MaterialRequestService);
  private confirmation = inject(ConfirmationService);
  private supplierService = inject(SupplierService);
  private toaster = inject(ToasterService);

  entity: MaterialRequestDto | null = null;
  fulfillmentStatus = signal<MrFulfillmentStatusDto | null>(null);
  actionLoading = signal(false);
  suppliers = signal<any[]>([]);
  showConvertPanel = signal(false);
  selectedSupplierId = '';

  // Per-item supplier split (Create > Split by Supplier)
  showSplitPanel = signal(false);
  splitSelections: Record<string, { supplierId: string; quantity: number }> = {};

  get workflowActions(): WorkflowAction[] {
    if (!this.entity) return [];
    const s = this.entity.status;
    const actions: WorkflowAction[] = [];
    if (s === 0) { // Draft
      actions.push({ name: 'submit', label: '::Submit', icon: 'paper-plane', color: 'primary' });
    }
    if (s === 1) { // Submitted
      // Purchase or Subcontracting with remaining un-ordered qty (ERPNext PR #47012 / commit 5a524854de)
      if ((this.entity.requestType === 0 || (this.entity.requestType as number) === 5) && (this.entity.perOrdered ?? 0) < 100) {
        actions.push({ name: 'convertToPO', label: '::CreatePurchaseOrder', icon: 'file-invoice', color: 'success' });
        actions.push({ name: 'createRFQ', label: '::CreateRFQ', icon: 'file-lines', color: 'primary' });
        actions.push({ name: 'splitBySupplier', label: '::SplitBySupplier', icon: 'code-branch', color: 'secondary' });
      }
      if (this.entity.requestType === 1 || this.entity.requestType === 2) { // Transfer/Issue
        actions.push({ name: 'createSE', label: '::CreateStockEntry', icon: 'truck', color: 'info' });
      }
      if (this.entity.requestType === 3 && (this.entity.perOrdered ?? 0) < 100) { // Manufacture (ERPNext PR #59584)
        actions.push({ name: 'createWO', label: '::CreateWorkOrder', icon: 'cogs', color: 'primary' });
      }
      actions.push({ name: 'stop', label: '::Stop', icon: 'stop-circle', color: 'warning' });
      actions.push({ name: 'cancel', label: '::Cancel', icon: 'ban', color: 'danger' });
    }
    if (s === 14) { // Stopped / Closed
      actions.push({ name: 'reopen', label: '::Reopen', icon: 'redo', color: 'primary' });
    }
    return actions;
  }

  get isOverdue(): boolean {
    if (!this.entity?.requiredByDate) return false;
    if (this.entity.status !== 1) return false; // only for submitted
    return new Date(this.entity.requiredByDate) < new Date(new Date().toDateString());
  }

  ngOnInit(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.get(id).subscribe({
      next: (result) => {
        this.entity = result;
        if (result.status !== 0 && this.service.getFulfillmentStatus) {
          this.service.getFulfillmentStatus(id).subscribe({
            next: fs => this.fulfillmentStatus.set(fs),
            error: (err: any) => this.handleError(err),
          });
        }
      },
      error: (err: any) => this.handleError(err),
    });
  }

  loadSuppliers(): void {
    if (this.suppliers().length) return;
    this.supplierService.getList({ skipCount: 0, maxResultCount: 500, sorting: '' } as any).subscribe({
      next: res => this.suppliers.set(res.items ?? []),
      error: (err: any) => this.handleError(err),
    });
  }

  getTypeLabel(type: number | undefined): string {
    return ['Purchase', 'Material Transfer', 'Material Issue', 'Manufacture'][type ?? 0] ?? 'Purchase';
  }

  getStatusLabel(status: number | undefined): string {
    if (status === 13) return 'Received';
    if (status === 14) return 'Stopped';
    return ['Draft', 'Submitted', 'Approved', 'Posted', 'Cancelled', 'Rejected'][status ?? 0] ?? 'Draft';
  }

  onWorkflowAction(action: string): void {
    switch (action) {
      case 'submit': this.submit(); break;
      case 'convertToPO': this.convertToPO(); break;
      case 'createRFQ': this.createRFQ(); break;
      case 'splitBySupplier': this.openSplitPanel(); break;
      case 'createSE': this.createStockEntry(); break;
      case 'createWO': this.createWorkOrders(); break;
      case 'stop': this.stopMR(); break;
      case 'reopen': this.reopenMR(); break;
      case 'cancel': this.cancelMR(); break;
    }
  }

  createRFQ(): void {
    if (!this.entity?.id) return;
    this.actionLoading.set(true);
    this.purchaseConversionService.convertMaterialRequestToRfq(this.entity.id).subscribe({
      next: (rfq) => {
        this.actionLoading.set(false);
        this.toaster.success('::SuccessfullyCreatedRFQ');
        this.router.navigate(['/purchasing/rfq']);
      },
      error: (err: any) => {
        this.actionLoading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  createWorkOrders(): void {
    if (!this.entity?.id) return;
    this.actionLoading.set(true);
    this.service.raiseWorkOrders(this.entity.id).subscribe({
      next: (res) => {
        this.actionLoading.set(false);
        if ((res?.createdCount ?? 0) > 0) {
          this.toaster.success('::WorkOrdersCreatedCount', undefined, { messageLocalizationParams: [String(res.createdCount)] });
          this.reload();
        } else {
          this.toaster.warn('::NoWorkOrdersCreatedHint');
        }
      },
      error: (err: any) => {
        this.actionLoading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  private submit(): void {
    this.actionLoading.set(true);
    this.service.submit(this.entity!.id!).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullySubmitted');
        this.actionLoading.set(false);
        this.reload();
      },
      error: (err: any) => { this.actionLoading.set(false); this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); }
    });
  }

  private stopMR(): void {
    this.confirmation.warn('::AreYouSure', '::Stop').subscribe((status) => {
      if (status === Confirmation.Status.confirm) {
        this.actionLoading.set(true);
        this.service.stop(this.entity!.id!).subscribe({
          next: () => {
            this.actionLoading.set(false);
            this.toaster.success('::SuccessfullyStopped');
            this.reload();
          },
          error: (err: any) => {
            this.actionLoading.set(false);
            this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
          }
        });
      }
    });
  }

  private reopenMR(): void {
    this.actionLoading.set(true);
    this.service.reopen(this.entity!.id!).subscribe({
      next: () => {
        this.actionLoading.set(false);
        this.toaster.success('::SuccessfullyUpdated');
        this.reload();
      },
      error: (err: any) => {
        this.actionLoading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  private cancelMR(): void {
    this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe((status) => {
      if (status === Confirmation.Status.confirm) {
        this.service.cancel(this.entity!.id!).subscribe({
          next: () => {
            this.toaster.success('::SuccessfullyCancelled');
            this.reload();
          },
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
        });
      }
    });
  }

  convertToPO(): void {
    this.loadSuppliers();
    this.showConvertPanel.set(true);
  }

  confirmConvertToPO(): void {
    if (!this.selectedSupplierId) {
      this.toaster.warn('::PleaseSelectSupplier');
      return;
    }
    this.actionLoading.set(true);
    this.purchaseConversionService.convertMaterialRequestToPurchaseOrder(this.entity!.id!, this.selectedSupplierId).subscribe({
      next: (po) => {
        this.actionLoading.set(false);
        this.showConvertPanel.set(false);
        this.toaster.success('::SuccessfullyCreated');
        this.router.navigate(['/purchasing/orders', po.id]);
      },
      error: (err: any) => {
        this.actionLoading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::ConversionFailed'));
      },
    });
  }

  openSplitPanel(): void {
    this.loadSuppliers();
    this.splitSelections = {};
    for (const item of this.entity?.items ?? []) {
      const pending = (item.quantity ?? 0) - (item.orderedQuantity ?? 0);
      if (pending > 0.0001) {
        this.splitSelections[item.id!] = { supplierId: '', quantity: pending };
      }
    }
    this.showSplitPanel.set(true);
  }

  pendingQty(item: any): number {
    return Math.max(0, (item.quantity ?? 0) - (item.orderedQuantity ?? 0));
  }

  confirmSplitConvert(): void {
    const items = Object.entries(this.splitSelections)
      .filter(([, sel]) => sel.supplierId && sel.quantity > 0)
      .map(([materialRequestItemId, sel]) => ({
        materialRequestItemId,
        supplierId: sel.supplierId,
        quantity: sel.quantity,
      }));

    if (!items.length) {
      this.toaster.warn('::PleaseSelectSupplier');
      return;
    }

    this.actionLoading.set(true);
    this.purchaseConversionService.createPurchaseOrdersFromMaterialRequest({
      materialRequestId: this.entity!.id!,
      items,
    }).subscribe({
      next: (result) => {
        this.actionLoading.set(false);
        this.showSplitPanel.set(false);
        this.toaster.success('::SuccessfullyCreated');
        if (result.purchaseOrders?.length === 1) {
          this.router.navigate(['/purchasing/orders', result.purchaseOrders[0].purchaseOrderId]);
        } else {
          this.reload();
        }
      },
      error: (err: any) => { this.actionLoading.set(false); this.toaster.error(extractAbpErrorMessage(err, '::ConversionFailed')); },
    });
  }

  createStockEntry(): void {
    const purpose = this.entity!.requestType === 1 ? 'MaterialTransfer' : 'MaterialIssue';
    this.router.navigate(['/inventory/stock-entries/new'], {
      queryParams: {
        purpose,
        materialRequestId: this.entity!.id,
        sourceWarehouse: (this.entity as any).sourceWarehouseId ?? '',
        targetWarehouse: (this.entity as any).targetWarehouseId ?? '',
      }
    });
  }

  private reload(): void {
    this.service.get(this.entity!.id!).subscribe({
      next: (result) => { this.entity = result; },
      error: (err: any) => this.handleError(err),
    });
  }

  private handleError(err: any): void {
    this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
  }
}
