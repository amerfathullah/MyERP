import { Component, OnInit, inject, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { ConfirmationService, Confirmation, ToasterService } from '@abp/ng.theme.shared';
import { LocalizationPipe } from '@abp/ng.core';
import { EmployeeGroupService } from '../../proxy/human-resources/employee-group.service';
import { EmployeeGroupDto } from '../../proxy/human-resources/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-employee-group-list',
  standalone: true,
  imports: [CommonModule, RouterModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header d-flex justify-content-between align-items-center">
        <h5 class="card-title mb-0">{{ '::EmployeeGroups' | abpLocalization }}</h5>
        <a routerLink="/hr/employee-groups/new" class="btn btn-primary btn-sm">{{ '::NewEmployeeGroup' | abpLocalization }}</a>
      </div>
      <div class="card-body">
        <table class="table table-bordered table-hover">
          <thead class="table-light">
            <tr>
              <th>{{ '::GroupName' | abpLocalization }}</th>
              <th>{{ '::MemberCount' | abpLocalization }}</th>
              <th>{{ '::Status' | abpLocalization }}</th>
              <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
            </tr>
          </thead>
          <tbody>
            @for (item of items; track item.id) {
              <tr>
                <td>
                  <a [routerLink]="['/hr/employee-groups', item.id, 'edit']" class="fw-semibold">
                    {{ item.groupName }}
                  </a>
                </td>
                <td>
                  <span class="badge bg-secondary">{{ item.items?.length || 0 }} {{ '::Members' | abpLocalization }}</span>
                </td>
                <td>
                  @if (item.isDisabled) {
                    <span class="badge bg-warning text-dark">{{ '::Disabled' | abpLocalization }}</span>
                  } @else {
                    <span class="badge bg-success">{{ '::Active' | abpLocalization }}</span>
                  }
                </td>
                <td class="text-end">
                  <a [routerLink]="['/hr/employee-groups', item.id, 'edit']" class="btn btn-sm btn-outline-primary me-2">{{ '::Edit' | abpLocalization }}</a>
                  <button class="btn btn-sm btn-outline-danger" (click)="delete(item)">{{ '::Delete' | abpLocalization }}</button>
                </td>
              </tr>
            } @empty {
              <tr>
                <td colspan="4" class="text-center text-muted py-4">{{ '::NoEmployeeGroupsConfigured' | abpLocalization }}</td>
              </tr>
            }
          </tbody>
        </table>
      </div>
    </div>
  `
})
export class EmployeeGroupListComponent implements OnInit {
  private service = inject(EmployeeGroupService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);

  items: EmployeeGroupDto[] = [];

  ngOnInit() {
    this.load();
  }

  load(): void {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.service.getList({ companyId, maxResultCount: 100, skipCount: 0 } as any).subscribe({
      next: res => {
        this.items = res.items ?? [];
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  delete(item: EmployeeGroupDto): void {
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
