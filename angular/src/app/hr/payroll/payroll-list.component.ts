import { Component, OnInit, inject, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterModule } from '@angular/router';
import { ReactiveFormsModule, FormBuilder, Validators } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { PayrollStore } from '../store/payroll.store';
import { PayrollService } from '../../proxy/human-resources/payroll.service';
import { CompanyService } from '../../proxy/core/company.service';
import type { CompanyDto } from '../../proxy/core/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

import { PaginationComponent, type PageEvent } from '../../shared/components/pagination/pagination.component';

@Component({
  selector: 'app-payroll-list',
  standalone: true,
  imports: [
    PaginationComponent, CommonModule, FormsModule, RouterModule, ReactiveFormsModule, PageModule, LocalizationPipe,
    StatusBadgeComponent],
  templateUrl: './payroll-list.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./payroll-list.component.scss'],
})
export class PayrollListComponent implements OnInit {
  readonly store = inject(PayrollStore);
  private fb = inject(FormBuilder);
  private companyService = inject(CompanyService);
  private payrollService = inject(PayrollService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService, { optional: true });

  companies = signal<CompanyDto[]>([]);
  showCreateForm = false;
  isLoadingPreview = false;
  isRunningPayroll = false;
  employeePreview = signal<any>(null);

  months = [
    { value: 1, labelKey: '::January' }, { value: 2, labelKey: '::February' }, { value: 3, labelKey: '::March' },
    { value: 4, labelKey: '::April' }, { value: 5, labelKey: '::May' }, { value: 6, labelKey: '::June' },
    { value: 7, labelKey: '::July' }, { value: 8, labelKey: '::August' }, { value: 9, labelKey: '::September' },
    { value: 10, labelKey: '::October' }, { value: 11, labelKey: '::November' }, { value: 12, labelKey: '::December' },
  ];

  createForm = this.fb.group({
    companyId: ['', Validators.required],
    year: [new Date().getFullYear(), [Validators.required, Validators.min(2020)]],
    month: [new Date().getMonth() + 1, [Validators.required, Validators.min(1), Validators.max(12)]],
  });

  currentPage = 0;
  pageSize = 20;
  searchTerm = '';
  statusFilter = '';

  ngOnInit(): void {
    const cid = this.companyContext?.currentCompanyId?.() || '';
    if (cid && !this.createForm.controls.companyId.value) {
      this.createForm.patchValue({ companyId: cid });
    }
    this.loadData();
    this.companyService.getList({ skipCount: 0, maxResultCount: 100, sorting: '' })
      .subscribe(r => this.companies.set(r.items ?? []));
  }

  loadData(): void {
    this.store.load({
      companyId: this.companyContext?.currentCompanyId?.() || undefined,
      skipCount: this.currentPage * this.pageSize,
      maxResultCount: this.pageSize,
      sorting: 'year DESC, month DESC',
      filter: this.searchTerm || undefined,
      status: this.statusFilter || undefined,
    });
  }

  onSearch(term: string): void {
    this.searchTerm = term;
    this.currentPage = 0;
    this.loadData();
  }

  onStatusChange(status: string): void {
    this.statusFilter = status;
    this.currentPage = 0;
    this.loadData();
  }

  onPageChange(event: any): void {
    this.currentPage = event.pageIndex;
    this.loadData();
  }

  toggleCreateForm(): void {
    this.showCreateForm = !this.showCreateForm;
    if (!this.showCreateForm) this.employeePreview.set(null);
  }

  previewEmployees(): void {
    if (this.createForm.invalid) return;
    this.isLoadingPreview = true;
    this.payrollService.getEmployeePreview(this.createForm.getRawValue() as any).subscribe({
      next: (result: any) => {
        this.employeePreview.set(result);
        this.isLoadingPreview = false;
      },
      error: (err: any) => {
        this.isLoadingPreview = false;
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  runPayroll(): void {
    if (this.createForm.invalid) {
      this.createForm.markAllAsTouched();
      return;
    }
    this.isRunningPayroll = true;
    this.payrollService.create(this.createForm.getRawValue() as any).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullyCreated');
        this.showCreateForm = false;
        this.employeePreview.set(null);
        this.isRunningPayroll = false;
        this.loadData();
      },
      error: (err: any) => {
        this.isRunningPayroll = false;
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    });
  }
}
