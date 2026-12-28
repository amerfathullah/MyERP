import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { IssueService } from '../../proxy/support/issue.service';
import { ToasterService } from '@abp/ng.theme.shared';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { CompanyService } from '../../proxy/core/company.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';

import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-issue-form',
  standalone: true,
  imports: [AutoValidationDirective, SaveShortcutDirective, CommonModule, RouterModule, ReactiveFormsModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="(isEditMode() ? '::EditIssue' : '::NewIssue') | abpLocalization">
      <form [formGroup]="form" (ngSubmit)="save()" (appSaveShortcut)="save()">
        <div class="card mb-3">
          <div class="card-body">
            <div class="row g-3">
              <div class="col-md-8">
                <label class="form-label">{{ '::Subject' | abpLocalization }} *</label>
                <input type="text" class="form-control" formControlName="subject" maxlength="500">
              </div>
              <div class="col-md-4">
                <label class="form-label">{{ '::Company' | abpLocalization }} *</label>
                <select class="form-select" formControlName="companyId">
                  <option value="">{{ '::SelectCompany' | abpLocalization }}</option>
                  @for (c of companies(); track c.id) {
                    <option [value]="c.id">{{ c.name }}</option>
                  }
                </select>
              </div>
            </div>
            <div class="row g-3 mt-2">
              <div class="col-md-4">
                <label class="form-label">{{ '::Priority' | abpLocalization }}</label>
                <select class="form-select" formControlName="priority">
                  <option value="Low">{{ '::Low' | abpLocalization }}</option>
                  <option value="Medium">{{ '::Medium' | abpLocalization }}</option>
                  <option value="High">{{ '::High' | abpLocalization }}</option>
                  <option value="Urgent">{{ '::Urgent' | abpLocalization }}</option>
                </select>
              </div>
              <div class="col-md-4">
                <label class="form-label">{{ '::IssueType' | abpLocalization }}</label>
                <select class="form-select" formControlName="issueType">
                  <option value="">-- Select --</option>
                  <option value="Bug">{{ '::Bug' | abpLocalization }}</option>
                  <option value="Feature Request">{{ '::FeatureRequest' | abpLocalization }}</option>
                  <option value="Complaint">{{ '::Complaint' | abpLocalization }}</option>
                  <option value="Question">{{ '::Question' | abpLocalization }}</option>
                  <option value="Other">{{ '::Other' | abpLocalization }}</option>
                </select>
              </div>
              <div class="col-md-4">
                <label class="form-label">{{ '::RaisedVia' | abpLocalization }}</label>
                <select class="form-select" formControlName="raisedVia">
                  <option value="">-- Select --</option>
                  <option value="Email">{{ '::Email' | abpLocalization }}</option>
                  <option value="Phone">{{ '::Phone' | abpLocalization }}</option>
                  <option value="Website">{{ '::Website' | abpLocalization }}</option>
                  <option value="Walk-In">Walk-In</option>
                </select>
              </div>
            </div>
            <div class="mt-3">
              <label class="form-label">{{ '::Description' | abpLocalization }}</label>
              <textarea class="form-control" formControlName="description" rows="5" maxlength="4000"></textarea>
            </div>
            <div class="row g-3 mt-2">
              <div class="col-md-6">
                <label class="form-label">{{ '::Customer' | abpLocalization }}</label>
                <select class="form-select" formControlName="customerId">
                  <option value="">{{ '::SelectCustomer' | abpLocalization }}</option>
                  @for (c of customers(); track c.id) {
                    <option [value]="c.id">{{ c.name }}</option>
                  }
                </select>
              </div>
              <div class="col-md-6">
                <label class="form-label">{{ '::AssignedTo' | abpLocalization }}</label>
                <select class="form-select" formControlName="assignedToId">
                  <option value="">{{ '::SelectEmployee' | abpLocalization }}</option>
                  @for (emp of employees(); track emp.id) {
                    <option [value]="emp.id">{{ emp.name }}</option>
                  }
                </select>
              </div>
            </div>
          </div>
        </div>

        <div class="d-flex justify-content-end gap-2">
          <a class="btn btn-secondary" [routerLink]="isEditMode() && editId ? ['/support/issues', editId] : ['/support/issues']">{{ '::Cancel' | abpLocalization }}</a>
          <button type="submit" class="btn btn-primary" [disabled]="form.invalid">
            <i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}
          </button>
        </div>
      </form>
    </abp-page>
  `,
})
export class IssueFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private route = inject(ActivatedRoute, { optional: true });
  private router = inject(Router);
  private service = inject(IssueService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);
  private customerService = inject(CustomerService);
  private companyService = inject(CompanyService);
  private employeeService = inject(EmployeeService, { optional: true });

  companies = signal<any[]>([]);
  customers = signal<any[]>([]);
  employees = signal<{ id: string; name: string }[]>([]);
  isEditMode = signal(false);
  editId: string | null = null;

  form = this.fb.group({
    companyId: ['', Validators.required],
    subject: ['', [Validators.required, Validators.maxLength(500)]],
    description: [''],
    priority: ['Medium'],
    issueType: [''],
    raisedVia: [''],
    customerId: [''],
    assignedToId: [''],
  });

  ngOnInit() {
    this.companyService.getList({ skipCount: 0, maxResultCount: 500, sorting: '' } as any).subscribe({
      next: (r) => this.companies.set(r.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
    this.customerService.getList({ skipCount: 0, maxResultCount: 500, sorting: '' } as any).subscribe({
      next: (r) => this.customers.set(r.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
    const cid = this.companyContext.currentCompanyId();
    if (cid) this.form.patchValue({ companyId: cid });

    if (this.employeeService) {
      this.employeeService.getList({ companyId: cid || undefined, maxResultCount: 200 } as any).subscribe({
        next: (r: any) => this.employees.set((r.items ?? []).map((e: any) => ({
          id: e.id,
          name: e.fullName || [e.firstName, e.lastName].filter(Boolean).join(' ') || e.employeeId || e.id,
        }))),
      });
    }

    this.editId = this.route?.snapshot?.paramMap?.get('id') ?? null;
    if (this.editId) {
      this.isEditMode.set(true);
      this.form.get('companyId')?.disable();
      this.service.get(this.editId).subscribe({
        next: (issue) => {
          this.form.patchValue({
            companyId: issue.companyId ?? cid ?? '',
            subject: issue.subject ?? '',
            description: issue.description ?? '',
            priority: issue.priority ?? 'Medium',
            issueType: issue.issueType ?? '',
            raisedVia: issue.raisedVia ?? '',
            customerId: issue.customerId ?? '',
            assignedToId: issue.assignedToId ?? '',
          });
          this.form.markAsPristine();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    }
  }

  save(): void {
    if (this.form.invalid) return;
    const val = this.form.getRawValue();
    if (this.isEditMode() && this.editId) {
      this.service.update(this.editId, {
        subject: val.subject!,
        description: val.description || undefined,
        priority: val.priority || undefined,
        issueType: val.issueType || undefined,
        raisedVia: val.raisedVia || undefined,
        customerId: val.customerId || undefined,
        assignedToId: val.assignedToId || undefined,
      }).subscribe({
        next: () => {
          this.form.markAsPristine();
          this.toaster.success('::SuccessfullyUpdated');
          this.router.navigate(['/support/issues', this.editId]);
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::SaveFailed')),
      });
      return;
    }

    this.service.create({
      companyId: val.companyId!,
      subject: val.subject!,
      description: val.description || undefined,
      priority: val.priority || undefined,
      issueType: val.issueType || undefined,
      raisedVia: val.raisedVia || undefined,
      customerId: val.customerId || undefined,
      assignedToId: val.assignedToId || undefined,
    }).subscribe({
      next: (created) => {
        this.form.markAsPristine();
        this.toaster.success('::SuccessfullyCreated');
        this.router.navigate(['/support/issues', created.id]);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::CreateFailed')),
    });
  }

  hasUnsavedChanges(): boolean { return this.form.dirty; }
}
