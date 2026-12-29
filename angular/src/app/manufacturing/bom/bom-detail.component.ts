import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import type { BomDto } from '../../proxy/manufacturing/models';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-bom-detail',
  standalone: true,
  imports: [CommonModule, RouterModule, LocalizationPipe, BreadcrumbComponent, ActivityLogComponent, DocumentConnectionsComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="container-fluid">
      <app-breadcrumb />
      @if (bom(); as b) {
        <div class="card mb-3">
          <div class="card-header d-flex justify-content-between align-items-center">
            <h5 class="mb-0">
              <i class="fas fa-sitemap me-2"></i>{{ b.itemName || b.itemId }}
              @if (b.isActive) {
                <span class="badge bg-success ms-2">{{ '::Active' | abpLocalization }}</span>
              } @else {
                <span class="badge bg-secondary ms-2">{{ '::Inactive' | abpLocalization }}</span>
              }
              @if (b.isDefault) {
                <span class="badge bg-primary ms-2">{{ '::Default' | abpLocalization }}</span>
              }
            </h5>
            <div class="btn-group btn-group-sm">
              <button class="btn btn-outline-info" (click)="updateCost()" [disabled]="isUpdatingCost()">
                @if (isUpdatingCost()) {
                  <span class="spinner-border spinner-border-sm me-1"></span>
                }
                <i class="fas fa-calculator me-1"></i>{{ '::UpdateCost' | abpLocalization }}
              </button>
              <a [routerLink]="['/manufacturing/bom-explorer']" [queryParams]="{bomId: b.id}" class="btn btn-outline-secondary">
                <i class="fas fa-sitemap me-1"></i>{{ '::Manufacturing:BOMExplorer' | abpLocalization }}
              </a>
              <a [routerLink]="['/manufacturing/bom', b.id]" class="btn btn-outline-primary">
                <i class="fas fa-edit me-1"></i>{{ '::Edit' | abpLocalization }}
              </a>
              <button class="btn btn-outline-danger" (click)="deleteBom()" [disabled]="isDeleting()">
                @if (isDeleting()) {
                  <span class="spinner-border spinner-border-sm me-1"></span>
                }
                <i class="fas fa-trash me-1"></i>{{ '::Delete' | abpLocalization }}
              </button>
            </div>
          </div>
          <div class="card-body">
            <div class="row mb-4">
              <div class="col-md-3">
                <small class="text-muted">{{ '::Quantity' | abpLocalization }}</small>
                <div class="fw-bold fs-5">{{ b.quantity | number:'1.2-2' }}</div>
              </div>
              <div class="col-md-3">
                <small class="text-muted">{{ '::MaterialCost' | abpLocalization }}</small>
                <div class="fw-bold fs-5 text-primary">{{ (b.totalMaterialCost ?? b.totalCost) | number:'1.2-2' }}</div>
              </div>
              @if ((b.operatingCost ?? 0) > 0) {
                <div class="col-md-3">
                  <small class="text-muted">{{ '::OperatingCost' | abpLocalization }}</small>
                  <div class="fw-bold fs-5 text-info">{{ b.operatingCost | number:'1.2-2' }}</div>
                </div>
              }
              @if ((b.secondaryItemsCost ?? 0) > 0) {
                <div class="col-md-3">
                  <small class="text-muted">{{ '::SecondaryItemsCost' | abpLocalization }}</small>
                  <div class="fw-bold fs-5 text-warning">-{{ b.secondaryItemsCost | number:'1.2-2' }}</div>
                </div>
              }
              <div class="col-md-3">
                <small class="text-muted">{{ '::TotalCost' | abpLocalization }}</small>
                <div class="fw-bold fs-5 text-success">{{ b.totalCost | number:'1.2-2' }}</div>
              </div>
            </div>

            <!-- Materials -->
            <h6 class="mb-3"><i class="fas fa-cube me-2"></i>{{ '::Materials' | abpLocalization }} ({{ b.items?.length || 0 }})</h6>
            @if ((b.items?.length ?? 0) > 0) {
              <table class="table table-hover table-sm mb-4">
                <thead class="table-light">
                  <tr>
                    <th style="width: 40px">#</th>
                    <th>{{ '::Item' | abpLocalization }}</th>
                    <th class="text-end" style="width: 100px">{{ '::Quantity' | abpLocalization }}</th>
                    <th class="text-end" style="width: 120px">{{ '::Rate' | abpLocalization }}</th>
                    <th class="text-end" style="width: 120px">{{ '::Amount' | abpLocalization }}</th>
                  </tr>
                </thead>
                <tbody>
                  @for (item of b.items; track item.itemId; let i = $index) {
                    <tr>
                      <td class="text-muted">{{ i + 1 }}</td>
                      <td>
                        <a [routerLink]="['/inventory/items', item.itemId]" class="text-decoration-none">{{ item.itemName || item.itemId }}</a>
                      </td>
                      <td class="text-end">{{ item.quantity | number:'1.2-4' }}</td>
                      <td class="text-end">{{ item.rate | number:'1.2-2' }}</td>
                      <td class="text-end fw-bold">{{ item.amount | number:'1.2-2' }}</td>
                    </tr>
                  }
                </tbody>
                <tfoot>
                  <tr class="table-light">
                    <td colspan="4" class="text-end fw-bold">{{ '::Total' | abpLocalization }}</td>
                    <td class="text-end fw-bold">{{ (b.totalMaterialCost ?? b.totalCost) | number:'1.2-2' }}</td>
                  </tr>
                </tfoot>
              </table>
            }

            <!-- Operations -->
            @if ((b.operations?.length ?? 0) > 0) {
              <h6 class="mb-3"><i class="fas fa-cogs me-2"></i>{{ '::Operations' | abpLocalization }} ({{ b.operations?.length }})</h6>
              <table class="table table-hover table-sm mb-4">
                <thead class="table-light">
                  <tr>
                    <th style="width: 70px">{{ '::Sequence' | abpLocalization }}</th>
                    <th>{{ '::Operation' | abpLocalization }}</th>
                    <th>{{ '::Workstation' | abpLocalization }}</th>
                    <th class="text-end" style="width: 100px">{{ '::Time' | abpLocalization }} (min)</th>
                    <th class="text-end" style="width: 100px">{{ '::BatchSize' | abpLocalization }}</th>
                    <th class="text-end" style="width: 120px">{{ '::Cost' | abpLocalization }}</th>
                  </tr>
                </thead>
                <tbody>
                  @for (op of b.operations; track op.sequenceId) {
                    <tr>
                      <td><span class="badge bg-secondary">{{ op.sequenceId }}</span></td>
                      <td>{{ op.description || op.operationId }}</td>
                      <td>{{ op.workstationId || '—' }}</td>
                      <td class="text-end">{{ op.timeInMins | number:'1.0-0' }}</td>
                      <td class="text-end">{{ op.batchSize || '—' }}</td>
                      <td class="text-end fw-bold">{{ op.operatingCost | number:'1.2-2' }}</td>
                    </tr>
                  }
                </tbody>
                <tfoot>
                  <tr class="table-light">
                    <td colspan="5" class="text-end fw-bold">{{ '::TotalOperatingCost' | abpLocalization }}</td>
                    <td class="text-end fw-bold">{{ b.operatingCost | number:'1.2-2' }}</td>
                  </tr>
                </tfoot>
              </table>
            }

            <!-- Secondary Items -->
            @if ((b.secondaryItems?.length ?? 0) > 0) {
              <h6 class="mb-3"><i class="fas fa-recycle me-2"></i>{{ '::SecondaryItems' | abpLocalization }}</h6>
              <table class="table table-hover table-sm">
                <thead class="table-light">
                  <tr>
                    <th>{{ '::Item' | abpLocalization }}</th>
                    <th>{{ '::Type' | abpLocalization }}</th>
                    <th>{{ '::ValuationType' | abpLocalization }}</th>
                    <th class="text-end">{{ '::Quantity' | abpLocalization }}</th>
                    <th class="text-end">{{ '::Rate' | abpLocalization }}</th>
                    <th class="text-end">{{ '::CostAllocation' | abpLocalization }} %</th>
                  </tr>
                </thead>
                <tbody>
                  @for (si of b.secondaryItems; track si.itemId) {
                    <tr>
                      <td>{{ si.itemName || si.itemId }}</td>
                      <td>
                        @switch (si.secondaryItemType) {
                          @case (0) { <span class="badge bg-info">Co-Product</span> }
                          @case (1) { <span class="badge bg-success">By-Product</span> }
                          @case (2) { <span class="badge bg-warning text-dark">Scrap</span> }
                        }
                      </td>
                      <td>
                        @switch (si.valuationType) {
                          @case (0) { <span class="badge bg-secondary">{{ '::ValuationRate' | abpLocalization }}</span> }
                          @case (1) { <span class="badge bg-primary">{{ '::PercentageOfComponentCost' | abpLocalization }}</span> }
                          @case (2) { <span class="badge bg-dark">{{ '::Manual' | abpLocalization }}</span> }
                          @default { <span class="badge bg-secondary">{{ '::ValuationRate' | abpLocalization }}</span> }
                        }
                      </td>
                      <td class="text-end">{{ si.quantity | number:'1.2-2' }}</td>
                      <td class="text-end">{{ si.rate | number:'1.2-2' }}</td>
                      <td class="text-end">{{ si.costAllocationPercentage | number:'1.1-1' }}%</td>
                    </tr>
                  }
                </tbody>
              </table>
            }
          </div>
        </div>

        <app-document-connections [documentType]="'BillOfMaterials'" [documentId]="bomId" />

        <app-activity-log documentType="BillOfMaterials" [documentId]="bomId" />
      } @else {
        <div class="text-center py-5">
          <div class="spinner-border text-primary" role="status"></div>
        </div>
      }
    </div>
  `
})
export class BomDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private manufacturingService = inject(ManufacturingService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);

  bom = signal<BomDto | null>(null);
  bomId = '';
  isUpdatingCost = signal(false);
  isDeleting = signal(false);

  ngOnInit(): void {
    this.bomId = this.route.snapshot.paramMap.get('id') ?? '';
    this.loadBom();
  }

  updateCost(): void {
    this.isUpdatingCost.set(true);
    this.manufacturingService.updateBomCost(this.bomId).subscribe({
      next: () => {
        this.toaster.success('::CostUpdatedSuccessfully');
        this.isUpdatingCost.set(false);
        this.loadBom();
      },
      error: (err: any) => {
        this.isUpdatingCost.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  deleteBom(): void {
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.isDeleting.set(true);
      this.manufacturingService.deleteBom(this.bomId).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyDeleted');
          this.router.navigate(['/manufacturing/bom']);
        },
        error: (err: any) => {
          this.isDeleting.set(false);
          this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        },
      });
    });
  }
  private loadBom(): void {
    this.manufacturingService.getBom(this.bomId).subscribe({
      next: (data) => this.bom.set(data),
      error: (err: any) => { this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); this.router.navigate(['/manufacturing/bom']); }
    });
  }
}
