import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { LocalizationPipe } from '@abp/ng.core';
import { MaintenanceService } from '../../proxy/assets/maintenance.service';
import type { MaintenanceVisitDto } from '../../proxy/assets/models';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SerialNoService } from '../../proxy/inventory/serial-no.service';
import { SalesPersonService } from '../../proxy/sales/sales-person.service';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { ToasterService } from '@abp/ng.theme.shared';
import { ConfirmationService, Confirmation } from '@abp/ng.theme.shared';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-maintenance-visit-detail',
  standalone: true,
  imports: [CommonModule, RouterModule, LocalizationPipe, StatusBadgeComponent, ActivityLogComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    @if (visit(); as v) {
      <div class="card mb-4">
        <div class="card-header d-flex justify-content-between align-items-center">
          <h5 class="mb-0">
            {{ 'MyERP::MaintenanceVisit' | abpLocalization }}
            <app-status-badge [status]="getStatusLabel(v.completionStatus ?? 0)" />
          </h5>
          <div class="btn-group">
            @if ((v.completionStatus ?? 0) === 0 || (v.completionStatus ?? 0) === 1) {
              <a [routerLink]="['..', v.id, 'edit']" class="btn btn-sm btn-outline-primary">
                <i class="bi bi-pencil me-1"></i>{{ 'MyERP::Edit' | abpLocalization }}
              </a>
              <button type="button" class="btn btn-sm btn-success" (click)="complete()">
                <i class="bi bi-check-lg me-1"></i>{{ 'MyERP::MarkComplete' | abpLocalization }}
              </button>
            }
            @if ((v.completionStatus ?? 0) === 0) {
              <button type="button" class="btn btn-sm btn-outline-info" (click)="partiallyComplete()">
                <i class="bi bi-hourglass-split me-1"></i>{{ 'MyERP::MarkPartiallyComplete' | abpLocalization }}
              </button>
            }
            @if ((v.completionStatus ?? 0) !== 3) {
              <button type="button" class="btn btn-sm btn-outline-danger" (click)="cancel()">
                <i class="bi bi-x-lg me-1"></i>{{ 'MyERP::Cancel' | abpLocalization }}
              </button>
            }
            <a routerLink="/maintenance/visits" class="btn btn-sm btn-outline-secondary">
              <i class="bi bi-arrow-left me-1"></i>{{ 'MyERP::Back' | abpLocalization }}
            </a>
          </div>
        </div>
        <div class="card-body">
          <div class="row mb-4 g-3">
            <div class="col-md-3">
              <label class="form-label text-muted small">{{ 'MyERP::VisitDate' | abpLocalization }}</label>
              <div>
                {{ v.visitDate | date:'mediumDate' }}
                @if (v.visitTime) {
                  <span class="text-muted ms-1">{{ v.visitTime }}</span>
                }
              </div>
            </div>
            <div class="col-md-3">
              <label class="form-label text-muted small">{{ 'MyERP::MaintenanceType' | abpLocalization }}</label>
              <div>
                <span class="badge" [class]="getTypeBadge(v.maintenanceType ?? '')">
                  {{ v.maintenanceType }}
                </span>
              </div>
            </div>
            <div class="col-md-3">
              <label class="form-label text-muted small">{{ 'MyERP::Customer' | abpLocalization }}</label>
              <div>{{ customerName() || '-' }}</div>
            </div>
            <div class="col-md-3">
              <label class="form-label text-muted small">{{ 'MyERP::References' | abpLocalization }}</label>
              <div class="d-flex flex-wrap gap-1">
                @if (v.maintenanceScheduleId) {
                  <a [routerLink]="['/maintenance/schedules', v.maintenanceScheduleId]" class="badge bg-primary-subtle text-primary text-decoration-none">
                    {{ 'MyERP::MaintenanceSchedule' | abpLocalization }}
                  </a>
                }
                @if (v.warrantyClaimId) {
                  <a [routerLink]="['/maintenance/warranty-claims', v.warrantyClaimId]" class="badge bg-warning-subtle text-warning-emphasis text-decoration-none">
                    {{ 'MyERP::WarrantyClaim' | abpLocalization }}
                  </a>
                }
                @if (!v.maintenanceScheduleId && !v.warrantyClaimId) {
                  <span>—</span>
                }
              </div>
            </div>
          </div>

          @if (v.purposes?.length) {
            <h6 class="mt-4 mb-2">{{ 'MyERP::WorkPerformed' | abpLocalization }}</h6>
            <div class="table-responsive">
              <table class="table table-sm table-bordered">
                <thead class="table-light">
                  <tr>
                    <th>{{ 'MyERP::Item' | abpLocalization }}</th>
                    <th>{{ 'MyERP::SerialNo' | abpLocalization }}</th>
                    <th>{{ 'MyERP::ServicePerson' | abpLocalization }}</th>
                    <th>{{ 'MyERP::WorkDone' | abpLocalization }}</th>
                    <th>{{ 'MyERP::Details' | abpLocalization }}</th>
                  </tr>
                </thead>
                <tbody>
                  @for (p of v.purposes; track p.id) {
                    <tr>
                      <td>{{ p.itemName || '-' }}</td>
                      <td>{{ getSerialNoLabel(p.serialNoId ?? undefined) }}</td>
                      <td>{{ getServicePersonLabel(p.servicePersonId ?? undefined) }}</td>
                      <td>{{ p.workDone }}</td>
                      <td>{{ p.workDetails || '-' }}</td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          }

          @if (v.customerFeedback) {
            <div class="mt-4">
              <label class="form-label text-muted small">{{ 'MyERP::CustomerFeedback' | abpLocalization }}</label>
              <div class="p-2 bg-light rounded border">{{ v.customerFeedback }}</div>
            </div>
          }
        </div>
      </div>

      @if (v.id) {
        <app-activity-log documentType="MaintenanceVisit" [documentId]="v.id" />
      }
    }
  `,
})
export class MaintenanceVisitDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private service = inject(MaintenanceService);
  private customerService = inject(CustomerService);
  private serialNoService = inject(SerialNoService, { optional: true });
  private salesPersonService = inject(SalesPersonService, { optional: true });
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);

  visit = signal<MaintenanceVisitDto | null>(null);
  customerName = signal('');
  serialNoNames = signal<Record<string, string>>({});
  servicePersonNames = signal<Record<string, string>>({});

  ngOnInit() {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.getVisit(id).subscribe({
      next: (v) => {
        this.visit.set(v);
        if (v.customerId) this.loadCustomerName(v.customerId);
        this.resolvePurposeLookups(v);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  private loadCustomerName(id: string) {
    this.customerService.get(id).subscribe({
      next: (c: any) => this.customerName.set(c.name || c.id),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  private resolvePurposeLookups(v: MaintenanceVisitDto) {
    const serialIds = [...new Set((v.purposes ?? []).map(p => p.serialNoId).filter((x): x is string => !!x))];
    if (serialIds.length > 0 && this.serialNoService) {
      serialIds.forEach(sid => {
        this.serialNoService!.get(sid).subscribe({
          next: (sn: any) => this.serialNoNames.update(m => ({ ...m, [sid]: sn.serialNumber || sid })),
        });
      });
    }

    const spIds = [...new Set((v.purposes ?? []).map(p => p.servicePersonId).filter((x): x is string => !!x))];
    if (spIds.length > 0 && this.salesPersonService) {
      spIds.forEach(spId => {
        this.salesPersonService!.get(spId).subscribe({
          next: (sp: any) => this.servicePersonNames.update(m => ({ ...m, [spId]: sp.name || spId })),
        });
      });
    }
  }

  getSerialNoLabel(id: string | undefined): string {
    if (!id) return '-';
    return this.serialNoNames()[id] || id.substring(0, 8);
  }

  getServicePersonLabel(id: string | undefined): string {
    if (!id) return '-';
    return this.servicePersonNames()[id] || id.substring(0, 8);
  }

  complete() {
    this.confirmation.warn('MyERP::AreYouSure', 'MyERP::AreYouSure').subscribe((status) => {
      if (status === Confirmation.Status.confirm) {
        this.service.completeVisit(this.visit()!.id!).subscribe({
          next: (v) => {
            this.visit.set(v);
            this.toaster.success('MyERP::SuccessfullyCompleted');
          },
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
        });
      }
    });
  }

  partiallyComplete() {
    this.confirmation.warn('MyERP::AreYouSure', 'MyERP::AreYouSure').subscribe((status) => {
      if (status === Confirmation.Status.confirm) {
        this.service.partiallyCompleteVisit(this.visit()!.id!).subscribe({
          next: (v) => {
            this.visit.set(v);
            this.toaster.success('MyERP::SuccessfullySaved');
          },
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
        });
      }
    });
  }

  cancel() {
    this.confirmation.warn('MyERP::CancelVisitConfirmation', 'MyERP::AreYouSure').subscribe((status) => {
      if (status === Confirmation.Status.confirm) {
        this.service.cancelVisit(this.visit()!.id!).subscribe({
          next: (v) => {
            this.visit.set(v);
            this.toaster.success('MyERP::SuccessfullyCancelled');
          },
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
        });
      }
    });
  }

  getStatusLabel(status: number): string {
    return ['Open', 'Partially Completed', 'Completed', 'Cancelled'][status] ?? 'Unknown';
  }

  getStatusVariant(status: number): string {
    return ['warning', 'info', 'success', 'danger'][status] ?? 'secondary';
  }

  getTypeBadge(type: string): string {
    switch (type) {
      case 'Breakdown': return 'bg-danger text-white';
      case 'Unscheduled': return 'bg-warning text-dark';
      default: return 'bg-info text-white';
    }
  }
}
