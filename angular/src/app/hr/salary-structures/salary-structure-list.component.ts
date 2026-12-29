import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { SalaryStructureService } from '../../proxy/human-resources/salary-structure.service';
import type { SalaryStructureDto } from '../../proxy/human-resources/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-salary-structure-list',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe, LoadingOverlayComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::SalaryStructures' | abpLocalization">
      <div class="d-flex justify-content-between align-items-center flex-wrap gap-2 mb-3">
        <div class="d-flex gap-2 align-items-center">
          <input type="search" class="form-control form-control-sm" style="width: 240px"
            [(ngModel)]="searchTerm" (keyup.enter)="load()"
            [placeholder]="'::Search' | abpLocalization" />
          <select class="form-select form-select-sm" style="width: auto"
            [(ngModel)]="statusFilter" (ngModelChange)="load()">
            <option value="">{{ '::All' | abpLocalization }}</option>
            <option value="Active">{{ '::Active' | abpLocalization }}</option>
            <option value="Inactive">{{ '::Inactive' | abpLocalization }}</option>
          </select>
          <button type="button" class="btn btn-outline-secondary btn-sm" (click)="load()">
            <i class="fa fa-search"></i>
          </button>
        </div>
        <button class="btn btn-primary btn-sm" routerLink="/hr/salary-structures/new">
          <i class="fa fa-plus me-1"></i>{{ '::NewSalaryStructure' | abpLocalization }}
        </button>
      </div>

      @if (isLoading) { <app-loading-overlay /> }

      @if (!isLoading && structures.length === 0) {
        <div class="text-center py-5">
          <i class="fa fa-money-bill-wave fa-3x text-muted mb-3 d-block"></i>
          <p class="text-muted">{{ '::NoSalaryStructuresYet' | abpLocalization }}</p>
        </div>
      } @else if (!isLoading) {
        <div class="card"><div class="card-body">
          <table class="table table-hover mb-0">
            <thead><tr>
              <th>{{ '::Name' | abpLocalization }}</th>
              <th>{{ '::PayrollFrequency' | abpLocalization }}</th>
              <th>{{ '::Components' | abpLocalization }}</th>
              <th>{{ '::Status' | abpLocalization }}</th>
              <th></th>
            </tr></thead>
            <tbody>
              @for (ss of structures; track ss.id) {
                <tr>
                  <td>{{ ss.name }}</td>
                  <td>{{ ss.payrollFrequency }}</td>
                  <td>{{ (ss.details ?? []).length }}</td>
                  <td><span class="badge" [class]="ss.isActive ? 'bg-success' : 'bg-secondary'">
                    {{ ss.isActive ? 'Active' : 'Inactive' }}
                  </span></td>
                  <td>
                    <a class="btn btn-sm btn-outline-primary" [routerLink]="['/hr/salary-structures', ss.id]">
                      <i class="fa fa-edit"></i>
                    </a>
                  </td>
                </tr>
              }
            </tbody>
          </table>
        </div></div>
      }
    </abp-page>
  `,
})
export class SalaryStructureListComponent implements OnInit {
  private service = inject(SalaryStructureService);
  private companyContext = inject(CompanyContextService, { optional: true });
  private toaster = inject(ToasterService);
  structures: SalaryStructureDto[] = [];
  isLoading = false;
  searchTerm = '';
  statusFilter = '';

  ngOnInit(): void {
    this.companyContext?.load?.();
    this.load();
  }

  load(): void {
    this.isLoading = true;
    const companyId = this.companyContext?.currentCompanyId?.() || undefined;
    this.service.getList({
      companyId,
      filter: this.searchTerm.trim() || undefined,
      status: this.statusFilter || undefined,
      skipCount: 0,
      maxResultCount: 50,
    }).subscribe({
      next: (r) => { this.structures = r.items ?? []; this.isLoading = false; },
      error: (err: any) => {
        this.isLoading = false;
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }
}
