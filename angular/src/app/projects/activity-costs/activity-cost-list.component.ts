import { Component, OnInit, inject, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterModule } from '@angular/router';
import { ConfirmationService, Confirmation, ToasterService } from '@abp/ng.theme.shared';
import { LocalizationPipe } from '@abp/ng.core';
import { ActivityCostService } from '../../proxy/projects/activity-cost.service';
import { ActivityTypeService } from '../../proxy/projects/activity-type.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { ActivityCostDto, ActivityTypeDto } from '../../proxy/projects/models';
import type { EmployeeDto } from '../../proxy/human-resources/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-activity-cost-list',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header d-flex justify-content-between align-items-center">
        <h5 class="card-title mb-0">{{ '::ActivityCosts' | abpLocalization }}</h5>
        <a routerLink="/projects/activity-costs/new" class="btn btn-primary btn-sm">{{ '::NewActivityCost' | abpLocalization }}</a>
      </div>
      <div class="card-body">
        <div class="row g-2 mb-3">
          <div class="col-md-4">
            <select class="form-select form-select-sm" [(ngModel)]="filterEmployeeId" (ngModelChange)="load()">
              <option value="">{{ '::AllEmployees' | abpLocalization }}</option>
              @for (e of employees; track e.id) {
                <option [value]="e.id">{{ e.fullName }}</option>
              }
            </select>
          </div>
          <div class="col-md-4">
            <select class="form-select form-select-sm" [(ngModel)]="filterActivityTypeId" (ngModelChange)="load()">
              <option value="">{{ '::AllActivityTypes' | abpLocalization }}</option>
              @for (a of activityTypes; track a.id) {
                <option [value]="a.id">{{ a.name }}</option>
              }
            </select>
          </div>
        </div>
        <table class="table table-bordered table-hover">
          <thead class="table-light">
            <tr>
              <th>{{ '::Employee' | abpLocalization }}</th>
              <th>{{ '::Department' | abpLocalization }}</th>
              <th>{{ '::ActivityType' | abpLocalization }}</th>
              <th class="text-end">{{ '::BillingRatePerHr' | abpLocalization }}</th>
              <th class="text-end">{{ '::CostingRatePerHr' | abpLocalization }}</th>
              <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
            </tr>
          </thead>
          <tbody>
            @for (item of items; track item.id) {
              <tr>
                <td>
                  <a [routerLink]="['/projects/activity-costs', item.id, 'edit']" class="fw-semibold">
                    {{ item.employeeName || item.employeeId }}
                  </a>
                </td>
                <td>{{ item.department || '—' }}</td>
                <td>{{ item.activityTypeName || item.activityTypeId }}</td>
                <td class="text-end">{{ item.billingRate | number:'1.2-2' }}</td>
                <td class="text-end">{{ item.costingRate | number:'1.2-2' }}</td>
                <td class="text-end">
                  <a [routerLink]="['/projects/activity-costs', item.id, 'edit']" class="btn btn-sm btn-outline-primary me-2">{{ '::Edit' | abpLocalization }}</a>
                  <button class="btn btn-sm btn-outline-danger" (click)="delete(item)">{{ '::Delete' | abpLocalization }}</button>
                </td>
              </tr>
            } @empty {
              <tr>
                <td colspan="6" class="text-center text-muted py-4">{{ '::NoActivityCostsConfigured' | abpLocalization }}</td>
              </tr>
            }
          </tbody>
        </table>
      </div>
    </div>
  `
})
export class ActivityCostListComponent implements OnInit {
  private service = inject(ActivityCostService);
  private employeeService = inject(EmployeeService, { optional: true });
  private activityTypeService = inject(ActivityTypeService, { optional: true });
  private companyContext = inject(CompanyContextService, { optional: true });
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);

  items: ActivityCostDto[] = [];
  employees: EmployeeDto[] = [];
  activityTypes: ActivityTypeDto[] = [];
  filterEmployeeId = '';
  filterActivityTypeId = '';

  ngOnInit() {
    const companyId = this.companyContext?.currentCompanyId() || undefined;
    this.employeeService?.getList({ companyId, skipCount: 0, maxResultCount: 500 } as any).subscribe({
      next: (r) => { this.employees = r.items ?? []; },
      error: () => { /* optional filter lookup */ },
    });
    this.activityTypeService?.getList().subscribe({
      next: (r) => { this.activityTypes = r ?? []; },
      error: () => { /* optional filter lookup */ },
    });
    this.load();
  }

  load(): void {
    this.service.getList({
      employeeId: this.filterEmployeeId || undefined,
      activityTypeId: this.filterActivityTypeId || undefined,
      maxResultCount: 200,
      skipCount: 0,
    } as any).subscribe({
      next: (res) => { this.items = res.items ?? []; },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::LoadFailed')),
    });
  }

  delete(item: ActivityCostDto): void {
    this.confirmation.warn('::AreYouSure', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.delete(item.id!).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyDeleted');
          this.load();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::Failed')),
      });
    });
  }
}
