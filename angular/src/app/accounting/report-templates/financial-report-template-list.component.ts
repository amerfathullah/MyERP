import { Component, OnInit, signal, inject, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { FinancialReportTemplateService } from '../../proxy/accounting/financial-report-template.service';
import { FinancialReportTemplateDto } from '../../proxy/accounting/models';
import { Router, RouterLink } from '@angular/router';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { PaginationComponent } from '../../shared/components/pagination/pagination.component';

@Component({
  standalone: true,
  selector: 'app-financial-report-template-list',
  imports: [CommonModule, FormsModule, LocalizationPipe, PaginationComponent, RouterLink],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="container-fluid py-3">
      <div class="card">
        <div class="card-header d-flex justify-content-between align-items-center">
          <h5 class="mb-0"><i class="fa fa-file-alt me-2"></i>{{ '::FinancialReportTemplates' | abpLocalization }}</h5>
          <button class="btn btn-primary btn-sm" (click)="showCreateForm = !showCreateForm">
            <i class="fa fa-plus me-1"></i>{{ '::NewTemplate' | abpLocalization }}
          </button>
        </div>

        @if (showCreateForm) {
          <div class="card-body border-bottom bg-light">
            <div class="row g-2">
              <div class="col-md-4">
                <label class="form-label">{{ '::Name' | abpLocalization }}</label>
                <input class="form-control form-control-sm" [(ngModel)]="newName" [placeholder]="'::Name' | abpLocalization">
              </div>
              <div class="col-md-3">
                <label class="form-label">{{ '::ReportType' | abpLocalization }}</label>
                <select class="form-select form-select-sm" [(ngModel)]="newReportType">
                  <option [ngValue]="0">Profit & Loss</option>
                  <option [ngValue]="1">Balance Sheet</option>
                  <option [ngValue]="2">Cash Flow</option>
                  <option [ngValue]="3">Custom</option>
                </select>
              </div>
              <div class="col-md-3">
                <label class="form-label">{{ '::Description' | abpLocalization }}</label>
                <input class="form-control form-control-sm" [(ngModel)]="newDescription">
              </div>
              <div class="col-md-2 d-flex align-items-end">
                <button class="btn btn-success btn-sm w-100" (click)="create()" [disabled]="!newName">
                  <i class="fa fa-check me-1"></i>{{ '::Save' | abpLocalization }}
                </button>
              </div>
            </div>
          </div>
        }

        @if (validationErrors(); as errors) {
          <div class="alert alert-warning m-3 d-flex justify-content-between align-items-start">
            <div>
              <strong><i class="fa fa-exclamation-triangle me-1"></i>{{ '::ValidationErrors' | abpLocalization }} — {{ validationTemplateName() }}</strong>
              <ul class="mb-0 mt-1 ps-3 small">
                @for (err of errors; track $index) {
                  <li>{{ err }}</li>
                }
              </ul>
            </div>
            <button type="button" class="btn-close" aria-label="Close" (click)="clearValidation()"></button>
          </div>
        }

        <div class="card-body p-0">
          @if (templates().length === 0) {
            <div class="text-center py-5 text-muted">
              <i class="fa fa-file-alt fa-3x mb-3 opacity-25"></i>
              <p>{{ '::NoFinancialReportTemplatesYet' | abpLocalization }}</p>
              <button class="btn btn-outline-primary btn-sm" (click)="showCreateForm = true">
                <i class="fa fa-plus me-1"></i>{{ '::NewTemplate' | abpLocalization }}
              </button>
            </div>
          } @else {
            <table class="table table-hover mb-0">
              <thead>
                <tr>
                  <th>{{ '::Name' | abpLocalization }}</th>
                  <th>{{ '::ReportType' | abpLocalization }}</th>
                  <th class="text-center">{{ '::Rows' | abpLocalization }}</th>
                  <th class="text-center">{{ '::Status' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
                </tr>
              </thead>
              <tbody>
                @for (t of templates(); track t.id) {
                  <tr>
                    <td>
                      <a routerLink="/accounting/report-templates/execute" class="text-decoration-none fw-medium">{{ t.name }}</a>
                      @if (t.isStandard) { <span class="badge bg-info ms-1">Standard</span> }
                    </td>
                    <td>{{ getReportTypeName(t.reportType) }}</td>
                    <td class="text-center">{{ t.rows.length }}</td>
                    <td class="text-center">
                      <span class="badge" [class.bg-success]="t.isEnabled" [class.bg-secondary]="!t.isEnabled">
                        {{ t.isEnabled ? 'Active' : 'Disabled' }}
                      </span>
                    </td>
                    <td class="text-end">
                      <div class="btn-group btn-group-sm">
                        <button class="btn btn-outline-info" (click)="validateTemplate(t)"
                          [disabled]="validatingId() === t.id"
                          [title]="'::Validate' | abpLocalization">
                          <i class="fa fa-check-circle"></i>
                        </button>
                        <button class="btn btn-outline-secondary" (click)="toggle(t)" [title]="t.isEnabled ? 'Disable' : 'Enable'">
                          <i class="fa" [class.fa-toggle-on]="t.isEnabled" [class.fa-toggle-off]="!t.isEnabled"></i>
                        </button>
                        @if (!t.isStandard) {
                          <button class="btn btn-outline-danger" (click)="remove(t)">
                            <i class="fa fa-trash"></i>
                          </button>
                        }
                      </div>
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          }
        </div>

        @if (totalCount() > 10) {
          <div class="card-footer">
            <app-pagination [totalCount]="totalCount()" [pageSize]="10" [currentPage]="currentPage" (pageChange)="onPageChange($event)"></app-pagination>
          </div>
        }
      </div>
    </div>
  `
})
export class FinancialReportTemplateListComponent implements OnInit {
  private templateService = inject(FinancialReportTemplateService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);
  private router = inject(Router);

  templates = signal<FinancialReportTemplateDto[]>([]);
  totalCount = signal(0);
  validatingId = signal<string | null>(null);
  validationTemplateName = signal('');
  validationErrors = signal<string[] | null>(null);
  currentPage = 0;
  showCreateForm = false;

  newName = '';
  newReportType = 0;
  newDescription = '';

  ngOnInit() {
    this.load();
  }

  load() {
    this.templateService.getList({
      skipCount: this.currentPage * 10, maxResultCount: 10, sorting: ''
    }).subscribe(res => {
      this.templates.set(res.items ?? []);
      this.totalCount.set(res.totalCount ?? 0);
    });
  }

  create() {
    if (!this.newName) return;
    this.templateService.create({
      name: this.newName,
      reportType: +this.newReportType,
      description: this.newDescription || undefined,
      rows: []
    }).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullyCreated');
        this.showCreateForm = false;
        this.newName = '';
        this.newDescription = '';
        this.load();
      },
      error: (err: any) => this.toaster.error(err?.error?.error?.message || '::OperationFailed'),
    });
  }

  toggle(t: FinancialReportTemplateDto) {
    this.templateService.toggle(t.id!).subscribe({
      next: () => this.load(),
      error: (err: any) => this.toaster.error(err?.error?.error?.message || '::OperationFailed'),
    });
  }

  validateTemplate(t: FinancialReportTemplateDto) {
    if (!t.id) return;
    this.validatingId.set(t.id);
    this.templateService.validate(t.id).subscribe({
      next: (errors) => {
        this.validatingId.set(null);
        const list = errors ?? [];
        if (list.length === 0) {
          this.clearValidation();
          this.toaster.success('::TemplateValid');
        } else {
          this.validationTemplateName.set(t.name ?? '');
          this.validationErrors.set(list);
          this.toaster.warn('::ValidationErrors');
        }
      },
      error: (err: any) => {
        this.validatingId.set(null);
        this.toaster.error(this.extractErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  clearValidation() {
    this.validationErrors.set(null);
    this.validationTemplateName.set('');
  }

  remove(t: FinancialReportTemplateDto) {
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.templateService.delete(t.id!).subscribe({
        next: () => { this.toaster.success('::SuccessfullyDeleted'); this.load(); },
        error: (err: any) => this.toaster.error(this.extractErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  onPageChange(event: any) {
    this.currentPage = event.pageIndex;
    this.load();
  }

  private extractErrorMessage(err: any, fallback: string): string {
    return err?.error?.error?.data?.detail
      || err?.error?.error?.data?.reason
      || err?.error?.error?.message
      || fallback;
  }

  getReportTypeName(type: number | undefined): string {
    switch (type) {
      case 0: return 'Profit & Loss';
      case 1: return 'Balance Sheet';
      case 2: return 'Cash Flow';
      case 3: return 'Custom';
      default: return 'Unknown';
    }
  }
}
