import { Component, inject, OnDestroy, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, RouterModule } from '@angular/router';
import { finalize, type Observable } from 'rxjs';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { ProductionPlanStore } from '../store/production-plan.store';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { DocumentWorkflowComponent, WorkflowAction } from '../../shared/components/document-workflow/document-workflow.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { ProductionPlanService } from '../../proxy/manufacturing/production-plan.service';
import type { PooledBinDetailsDto, ProductionPlanSummaryDto, ProductionPlanVisualizerDto } from '../../proxy/manufacturing/models';

import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-production-plan-detail',
  standalone: true,
  imports: [CommonModule, RouterModule, PageModule, LocalizationPipe, StatusBadgeComponent, LoadingOverlayComponent, ActivityLogComponent, DocumentWorkflowComponent, DocumentConnectionsComponent],
  templateUrl: './production-plan-detail.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./production-plan-detail.component.scss'],
})
export class ProductionPlanDetailComponent implements OnInit, OnDestroy {
  readonly store = inject(ProductionPlanStore);
  private planService = inject(ProductionPlanService);
  private route = inject(ActivatedRoute);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);
  actionLoading = signal(false);
  downloadingMaterials = signal(false);
  summaryReport = signal<ProductionPlanSummaryDto | null>(null);
  loadingSummary = signal(false);
  visualizerData = signal<ProductionPlanVisualizerDto | null>(null);
  pooledBins = signal<Record<string, PooledBinDetailsDto>>({});
  loadingBinItemId = signal<string | null>(null);
  private destroyed = false;

  ngOnInit(): void {
    const id = this.route.snapshot.paramMap.get('id');
    if (id) {
      this.store.loadOne(id);
      this.loadSummary(id);
      this.loadVisualizer(id);
    }
  }

  ngOnDestroy(): void {
    this.destroyed = true;
  }

  loadVisualizer(id?: string): void {
    const targetId = id ?? this.plan?.id;
    if (!targetId || !this.planService.getVisualizerData) return;
    this.planService.getVisualizerData(targetId).subscribe({
      next: res => this.visualizerData.set(res),
      error: (err: any) => this.handleError(err),
    });
  }

  loadSummary(id?: string): void {
    const targetId = id ?? this.plan?.id;
    if (!targetId) return;
    this.loadingSummary.set(true);
    this.planService.getSummaryReport(targetId).subscribe({
      next: (res) => {
        this.summaryReport.set(res);
        this.loadingSummary.set(false);
      },
      error: (err: any) => {
        this.loadingSummary.set(false);
        this.handleError(err);
      },
    });
  }

  private handleError(err: any): void {
    this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
  }

  private localization = inject(LocalizationService);

  get plan() { return this.store.selectedPlan(); }

  get workflowActions(): WorkflowAction[] {
    if (!this.plan) return [];
    const s = this.plan.status ?? 0;
    const actions: WorkflowAction[] = [];
    if (s === 0) {
      actions.push({ name: 'calculateMaterials', label: '::CalculateMaterials', icon: 'calculator', color: 'info' });
      actions.push({ name: 'submit', label: '::Submit', icon: 'paper-plane', color: 'primary' });
    }
    if (s === 1 || s === 2 || s === 5) {
      actions.push({ name: 'generateWorkOrders', label: '::GenerateWorkOrders', icon: 'industry', color: 'primary' });
      actions.push({ name: 'generateMaterialRequests', label: '::GenerateMaterialRequests', icon: 'boxes-stacked', color: 'warning' });
      actions.push({ name: 'close', label: '::Close', icon: 'lock', color: 'secondary' });
      actions.push({ name: 'cancel', label: '::Cancel', icon: 'ban', color: 'danger' });
    }
    if (s === 3) {
      actions.push({ name: 'close', label: '::Close', icon: 'lock', color: 'secondary' });
    }
    if (s === 6) {
      actions.push({ name: 'reopen', label: '::Reopen', icon: 'lock-open', color: 'primary' });
    }
    return actions;
  }

  getItemProgressPct(item: any): number {
    return item.plannedQty > 0 ? Math.min(100, ((item.producedQty ?? 0) / item.plannedQty) * 100) : 0;
  }

  isShortage(mr: any): boolean {
    return (mr.requiredQty ?? 0) > (mr.availableQty ?? 0);
  }

  checkPooledBin(mr: any): void {
    const companyId = this.plan?.companyId;
    const warehouseId = mr.warehouseId || this.plan?.forWarehouseId || this.plan?.rawMaterialGroupWarehouseId || this.plan?.subAssemblyWarehouseId;
    if (!companyId || !mr?.itemId || !warehouseId) return;
    this.loadingBinItemId.set(mr.itemId);
    this.planService.getPooledBinDetails(companyId, mr.itemId, warehouseId).subscribe({
      next: details => {
        this.loadingBinItemId.set(null);
        this.pooledBins.update(map => ({ ...map, [mr.itemId]: details }));
      },
      error: (err: any) => { this.loadingBinItemId.set(null); this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); },
    });
  }

  getStatusLabel(status: number | undefined): string {
    const keys = ['Draft', 'Submitted', 'InProcess', 'Completed', 'Cancelled', 'MaterialRequested', 'Closed'];
    return this.localization.instant('::' + (keys[status ?? 0] ?? 'Draft'));
  }

  onWorkflowAction(action: string): void {
    switch (action) {
      case 'submit': this.submit(); break;
      case 'calculateMaterials': this.calculateMaterials(); break;
      case 'generateWorkOrders': this.generateWorkOrders(); break;
      case 'generateMaterialRequests': this.generateMaterialRequests(); break;
      case 'close': this.close(); break;
      case 'reopen': this.reopen(); break;
      case 'cancel': this.cancel(); break;
    }
  }

  submit(): void {
    this.runAction(this.plan?.id, (id) => this.planService.submit(id), '::SuccessfullySubmitted', '::SubmitFailed');
  }

  calculateMaterials(): void {
    this.runAction(this.plan?.id, (id) => this.planService.calculateMaterialRequirements(id), '::SuccessfullyCalculated', '::CalculationFailed');
  }

  generateWorkOrders(): void {
    this.runAction(this.plan?.id, (id) => this.planService.generateWorkOrders(id), '::SuccessfullyGenerated', '::GenerationFailed');
  }

  generateMaterialRequests(): void {
    this.runAction(this.plan?.id, (id) => this.planService.generateMaterialRequests(id), '::SuccessfullyGenerated', '::GenerationFailed');
  }

  cancel(): void {
    if (!this.plan?.id || this.actionLoading()) return;
    const planId = this.plan.id;
    this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.runAction(planId, (id) => this.planService.cancel(id), '::SuccessfullyCancelled', '::CancelFailed');
    });
  }

  close(): void {
    if (!this.plan?.id || this.actionLoading()) return;
    const planId = this.plan.id;
    this.confirmation.warn('::CloseConfirmation', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.runAction(planId, (id) => this.planService.close(id), '::SuccessfullyClosed', '::CloseFailed');
    });
  }

  reopen(): void {
    if (!this.plan?.id || this.actionLoading()) return;
    const planId = this.plan.id;
    this.confirmation.warn('::ReopenConfirmation', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.runAction(planId, (id) => this.planService.reopen(id), '::SuccessfullyReopened', '::ReopenFailed');
    });
  }

  /** Reloads only once the action is done, so the page never shows the plan or summary from before it. */
  private runAction(
    id: string | undefined,
    request: (id: string) => Observable<unknown>,
    done: string,
    failed: string,
  ): void {
    if (!id || this.actionLoading()) return;
    this.actionLoading.set(true);
    request(id).pipe(finalize(() => this.actionLoading.set(false))).subscribe({
      next: () => {
        this.toaster.success(done);
        // The store is shared: once this page is closed it may already hold another plan.
        if (this.destroyed) return;
        this.store.loadOne(id);
        this.loadSummary(id);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, failed)),
    });
  }

  downloadRawMaterials(): void {
    if (!this.plan?.id || this.downloadingMaterials()) return;
    this.downloadingMaterials.set(true);
    this.planService.downloadRawMaterials(this.plan.id).subscribe({
      next: (rows) => {
        const headers = [
          'Item Code', 'Item Name', 'Description', 'Stock UOM', 'Warehouse',
          'Required Qty as per BOM', 'Projected Qty', 'Available Qty In Hand',
          'Ordered Qty', 'Planned Qty', 'Reserved Qty for Production',
          'Safety Stock', 'Required Qty', 'UOM',
        ];
        const escapeCell = (v: string | number | undefined): string =>
          `"${String(v ?? '').replace(/"/g, '""')}"`;
        const lines = [
          headers.map(escapeCell).join(','),
          ...rows.map((r) => [
            r.itemCode, r.itemName, r.description, r.stockUom, r.warehouse,
            r.requiredBomQty ?? 0, r.projectedQty ?? 0, r.actualQty ?? 0,
            r.orderedQty ?? 0, r.plannedQty ?? 0, r.reservedQtyForProduction ?? 0,
            r.safetyStock ?? 0, r.requiredQty ?? 0, r.uom,
          ].map(escapeCell).join(',')),
        ];
        const blob = new Blob([lines.join('\n')], { type: 'text/csv;charset=utf-8;' });
        const url = URL.createObjectURL(blob);
        const link = document.createElement('a');
        link.href = url;
        link.download = `${this.plan?.planNumber ?? 'production-plan'}-raw-materials.csv`;
        link.click();
        URL.revokeObjectURL(url);
        this.downloadingMaterials.set(false);
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToDownloadRawMaterials'));
        this.downloadingMaterials.set(false);
      },
    });
  }
}
