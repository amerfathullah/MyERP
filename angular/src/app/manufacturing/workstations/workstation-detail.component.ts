import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import type { WorkstationDto } from '../../proxy/manufacturing/models';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-workstation-detail',
  standalone: true,
  imports: [CommonModule, RouterModule, PageModule, LocalizationPipe, BreadcrumbComponent, ActivityLogComponent, DocumentConnectionsComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <app-breadcrumb />
    <abp-page [title]="ws?.name ?? ('::Workstation' | abpLocalization)">
      @if (ws) {
        <div class="d-flex justify-content-end mb-2">
          <a class="btn btn-outline-primary btn-sm" [routerLink]="['/manufacturing/workstations', ws.id, 'edit']">
            <i class="fa fa-pen me-1"></i>{{ '::Edit' | abpLocalization }}
          </a>
        </div>
      }
      @if (isLoading) {
        <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
      } @else if (ws) {
        <div class="row g-3 mb-4">
          <div class="col-md-3">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::ProductionCapacity' | abpLocalization }}</div>
              <div class="fs-3 fw-bold">{{ ws.productionCapacity }}</div>
            </div></div>
          </div>
          <div class="col-md-3">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::HourRate' | abpLocalization }}</div>
              <div class="fs-4 fw-bold text-primary">{{ ws.hourRate | number:'1.2-2' }}</div>
            </div></div>
          </div>
          <div class="col-md-3">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::Type' | abpLocalization }}</div>
              <div class="fs-5">{{ ws.workstationType ?? ('::General' | abpLocalization) }}</div>
            </div></div>
          </div>
          <div class="col-md-3">
            <div class="card text-center h-100"><div class="card-body">
              <div class="text-muted small">{{ '::Status' | abpLocalization }}</div>
              <span class="badge fs-6" [class]="ws.isActive !== false ? 'bg-success' : 'bg-secondary'">
                {{ (ws.isActive !== false ? '::Active' : '::Inactive') | abpLocalization }}
              </span>
            </div></div>
          </div>
        </div>

        @if (ws.costs?.length) {
          <div class="card mb-4"><div class="card-header"><h6 class="mb-0">{{ '::CostComponents' | abpLocalization }}</h6></div>
            <div class="card-body p-0">
              <table class="table table-hover mb-0">
                <thead><tr><th>{{ '::Component' | abpLocalization }}</th><th class="text-end">{{ '::AmountPerHr' | abpLocalization }}</th></tr></thead>
                <tbody>
                  @for (c of ws.costs; track $index) {
                    <tr><td>{{ c.name }}</td><td class="text-end">{{ c.amount | number:'1.2-2' }}</td></tr>
                  }
                </tbody>
                <tfoot><tr class="fw-bold"><td>{{ '::TotalHourRate' | abpLocalization }}</td><td class="text-end">{{ ws.hourRate | number:'1.2-2' }}</td></tr></tfoot>
              </table>
            </div>
          </div>
        }

        @if (ws.workingHours?.length) {
          <div class="card"><div class="card-header"><h6 class="mb-0">{{ '::WorkingHours' | abpLocalization }}</h6></div>
            <div class="card-body p-0">
              <table class="table table-hover mb-0">
                <thead><tr><th>{{ '::Day' | abpLocalization }}</th><th>{{ '::Start' | abpLocalization }}</th><th>{{ '::End' | abpLocalization }}</th></tr></thead>
                <tbody>
                  @for (h of ws.workingHours; track $index) {
                    <tr><td>{{ h.dayOfWeek }}</td><td>{{ h.startTime }}</td><td>{{ h.endTime }}</td></tr>
                  }
                </tbody>
              </table>
            </div>
          </div>
        }
        @if (ws.id) {
          <app-document-connections documentType="Workstation" [documentId]="ws.id" />
          <app-activity-log documentType="Workstation" [documentId]="ws.id" />
        }
      }
    </abp-page>
  `
})
export class WorkstationDetailComponent implements OnInit {
  private manufacturingService = inject(ManufacturingService);
  private route = inject(ActivatedRoute);
  private toaster = inject(ToasterService);
  ws: WorkstationDto | null = null;
  isLoading = false;

  ngOnInit() {
    const id = this.route.snapshot.paramMap.get('id');
    if (id) {
      this.isLoading = true;
      this.manufacturingService.getWorkstation(id).subscribe({
        next: w => { this.ws = w; this.isLoading = false; },
        error: (err: any) => {
          this.isLoading = false;
          this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        }
      });
    }
  }
}
