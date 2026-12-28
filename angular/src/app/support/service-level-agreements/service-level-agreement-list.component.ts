import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { FormsModule } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { ServiceLevelAgreementService } from '../../proxy/support/service-level-agreement.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { ServiceLevelAgreementDto } from '../../proxy/support/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-service-level-agreement-list',
  standalone: true,
  imports: [CommonModule, RouterModule, FormsModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::ServiceLevelAgreements' | abpLocalization">
      <div class="d-flex flex-wrap justify-content-between gap-2 mb-3">
        <div class="d-flex flex-wrap gap-2">
          <input type="text" class="form-control form-control-sm" style="width:200px"
            [(ngModel)]="searchTerm" (keyup.enter)="load()" [placeholder]="'::Placeholder:Search' | abpLocalization">
          <select class="form-select form-select-sm" style="width:160px" [(ngModel)]="filterEntityType" (change)="load()">
            <option value="">{{ '::AllTypes' | abpLocalization }}</option>
            <option value="Customer">{{ '::Customer' | abpLocalization }}</option>
            <option value="Customer Group">{{ '::CustomerGroup' | abpLocalization }}</option>
            <option value="Territory">{{ '::Territory' | abpLocalization }}</option>
          </select>
          <select class="form-select form-select-sm" style="width:140px" [(ngModel)]="filterIsActive" (change)="load()">
            <option [ngValue]="null">{{ '::AllStatuses' | abpLocalization }}</option>
            <option [ngValue]="true">{{ '::Active' | abpLocalization }}</option>
            <option [ngValue]="false">{{ '::Inactive' | abpLocalization }}</option>
          </select>
        </div>
        <button class="btn btn-primary btn-sm" routerLink="/support/service-level-agreements/new">
          <i class="fa fa-plus me-1"></i>{{ '::New' | abpLocalization }}
        </button>
      </div>
      <div class="table-responsive">
        <table class="table table-hover align-middle">
          <thead>
            <tr>
              <th>{{ '::Name' | abpLocalization }}</th>
              <th>{{ '::Scope' | abpLocalization }}</th>
              <th>{{ '::ValidityPeriod' | abpLocalization }}</th>
              <th>{{ '::ResponseTimeHours' | abpLocalization }}</th>
              <th>{{ '::ResolutionTimeHours' | abpLocalization }}</th>
              <th>{{ '::Priorities' | abpLocalization }}</th>
              <th>{{ '::Status' | abpLocalization }}</th>
              <th></th>
            </tr>
          </thead>
          <tbody>
            @for (item of items(); track item.id) {
              <tr>
                <td>
                  <a [routerLink]="'/support/service-level-agreements/' + item.id" class="text-decoration-none fw-medium">
                    {{ item.name }}
                  </a>
                  @if (item.isDefault) {
                    <span class="badge bg-primary ms-1">{{ '::Default' | abpLocalization }}</span>
                  }
                </td>
                <td>{{ item.entityType ? item.entityType : ('::CompanyDefault' | abpLocalization) }}</td>
                <td>
                  @if (item.startDate || item.endDate) {
                    <small>{{ item.startDate ? (item.startDate | date:'dd/MM/yyyy') : '—' }} – {{ item.endDate ? (item.endDate | date:'dd/MM/yyyy') : '—' }}</small>
                  } @else {
                    <span class="text-muted">—</span>
                  }
                </td>
                <td>{{ item.responseTimeHours }}h</td>
                <td>{{ item.resolutionTimeHours }}h</td>
                <td><span class="badge bg-secondary">{{ item.priorities?.length ?? 0 }}</span></td>
                <td>
                  @if (item.isActive !== false) {
                    <span class="badge bg-success">{{ '::Active' | abpLocalization }}</span>
                  } @else {
                    <span class="badge bg-secondary">{{ '::Inactive' | abpLocalization }}</span>
                  }
                </td>
                <td class="text-end">
                  <div class="btn-group btn-group-sm">
                    <a class="btn btn-outline-primary" [routerLink]="'/support/service-level-agreements/' + item.id"><i class="fa fa-edit"></i></a>
                    <button type="button" class="btn btn-outline-danger" (click)="delete(item)"><i class="fa fa-trash"></i></button>
                  </div>
                </td>
              </tr>
            } @empty {
              <tr>
                <td colspan="8" class="text-center text-muted py-4">{{ '::NoRecordsFound' | abpLocalization }}</td>
              </tr>
            }
          </tbody>
        </table>
      </div>
    </abp-page>
  `,
})
export class ServiceLevelAgreementListComponent implements OnInit {
  private service = inject(ServiceLevelAgreementService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);

  items = signal<ServiceLevelAgreementDto[]>([]);
  searchTerm = '';
  filterEntityType = '';
  filterIsActive: boolean | null = null;

  ngOnInit(): void { this.load(); }

  load(): void {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.service.getList({
      companyId,
      skipCount: 0,
      maxResultCount: 200,
      sorting: 'name',
      filter: this.searchTerm.trim() || undefined,
      entityType: this.filterEntityType || undefined,
      isActive: this.filterIsActive ?? undefined,
    }).subscribe({
      next: (r) => this.items.set(r.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  delete(item: ServiceLevelAgreementDto): void {
    this.confirmation.warn('::AreYouSureToDelete', '::AreYouSure').subscribe((status) => {
      if (status === Confirmation.Status.confirm) {
        this.service.delete(item.id!).subscribe({
          next: () => { this.toaster.success('::SuccessfullyDeleted'); this.load(); },
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::DeleteFailed')),
        });
      }
    });
  }
}
