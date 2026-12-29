import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { EmailTemplateService } from '../../proxy/core/email-template.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-email-template-list',
  standalone: true,
  imports: [CommonModule, FormsModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::EmailTemplates' | abpLocalization">
      <!-- Create/Edit Form -->
      @if (editMode) {
        <div class="card mb-3"><div class="card-body">
          <h6 class="card-title">{{ (editing ? '::EditTemplate' : '::NewTemplate') | abpLocalization }}</h6>
          <div class="row g-3">
            <div class="col-md-4">
              <label class="form-label">{{ '::Name' | abpLocalization }}</label>
              <input type="text" class="form-control" [(ngModel)]="formData.name" [disabled]="!!editing">
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ '::DocumentType' | abpLocalization }}</label>
              <select class="form-select" [(ngModel)]="formData.documentType">
                <option value="">{{ '::Any' | abpLocalization }}</option>
                <option value="SalesInvoice">{{ '::SalesInvoice' | abpLocalization }}</option>
                <option value="PurchaseInvoice">{{ '::PurchaseInvoice' | abpLocalization }}</option>
                <option value="SalesOrder">{{ '::SalesOrder' | abpLocalization }}</option>
                <option value="DeliveryNote">{{ '::DeliveryNote' | abpLocalization }}</option>
                <option value="PaymentEntry">{{ '::PaymentEntry' | abpLocalization }}</option>
                <option value="StatementOfAccounts">{{ '::StatementOfAccounts' | abpLocalization }}</option>
                <option value="Dunning">{{ '::Dunning' | abpLocalization }}</option>
              </select>
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ '::Subject' | abpLocalization }}</label>
              <input type="text" class="form-control" [(ngModel)]="formData.subject" [placeholder]="'::Placeholder:EmailSubjectVariableHint' | abpLocalization">
            </div>
            <div class="col-12">
              <label class="form-label">{{ '::Body' | abpLocalization }}</label>
              <textarea class="form-control" [(ngModel)]="formData.body" rows="8" [placeholder]="'::Placeholder:EmailBodyHtmlHint' | abpLocalization"></textarea>
            </div>
          </div>
          <div class="d-flex gap-2 mt-3">
            <button class="btn btn-primary btn-sm" (click)="saveTemplate()" [disabled]="!formData.name || !formData.subject || !formData.body">
              <i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}
            </button>
            <button class="btn btn-outline-info btn-sm" (click)="previewTemplate()" [disabled]="!editing">
              <i class="fa fa-eye me-1"></i>{{ '::Preview' | abpLocalization }}
            </button>
            <button class="btn btn-outline-secondary btn-sm" (click)="cancelEdit()">{{ '::Cancel' | abpLocalization }}</button>
          </div>
        </div></div>
      }

      @if (previewHtml) {
        <div class="card mb-3 border-info"><div class="card-body">
          <h6 class="card-title text-info"><i class="fa fa-eye me-1"></i>{{ '::Preview' | abpLocalization }}</h6>
          <p class="fw-bold">{{ '::Subject' | abpLocalization }}: {{ previewSubject }}</p>
          <hr>
          <div [innerHTML]="previewHtml"></div>
        </div></div>
      }

      @if (!editMode) {
        <div class="d-flex justify-content-end mb-3">
          <button class="btn btn-primary btn-sm" (click)="startCreate()">
            <i class="fa fa-plus me-1"></i>{{ '::NewTemplate' | abpLocalization }}
          </button>
        </div>
      }

      @if (isLoading) {
        <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
      }
      @if (!isLoading && templates.length === 0 && !editMode) {
        <div class="text-center py-5">
          <i class="fa fa-envelope-open-text fa-3x text-muted mb-3 d-block"></i>
          <p class="text-muted">{{ '::NoEmailTemplatesYet' | abpLocalization }}</p>
        </div>
      } @else if (!isLoading && templates.length > 0) {
        <div class="card"><div class="card-body">
          <table class="table table-hover mb-0">
            <thead><tr>
              <th>{{ '::Name' | abpLocalization }}</th>
              <th>{{ '::Subject' | abpLocalization }}</th>
              <th>{{ '::DocumentType' | abpLocalization }}</th>
              <th></th>
            </tr></thead>
            <tbody>
              @for (t of templates; track t.id) {
                <tr>
                  <td class="fw-medium">{{ t.name }}</td>
                  <td class="text-truncate" style="max-width:300px">{{ t.subject }}</td>
                  <td><span class="badge bg-light text-dark">{{ t.documentType || ('::Any' | abpLocalization) }}</span></td>
                  <td class="text-end">
                    <div class="btn-group btn-group-sm">
                      <button class="btn btn-outline-primary" (click)="startEdit(t)"><i class="fa fa-edit"></i></button>
                      <button class="btn btn-outline-danger" (click)="deleteTemplate(t.id)"><i class="fa fa-trash"></i></button>
                    </div>
                  </td>
                </tr>
              }
            </tbody>
          </table>
        </div></div>
      }
    </abp-page>
  `
})
export class EmailTemplateListComponent implements OnInit {
  private emailTemplateService = inject(EmailTemplateService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);

  templates: any[] = [];
  isLoading = false;
  editMode = false;
  editing: any = null;
  formData: any = { name: '', subject: '', body: '', documentType: '' };
  previewHtml = '';
  previewSubject = '';

  ngOnInit() { this.loadData(); }

  loadData() {
    this.isLoading = true;
    this.emailTemplateService.getList().subscribe({
      next: res => { this.templates = res ?? []; this.isLoading = false; },
      error: (err: any) => { this.isLoading = false; this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); }
    });
  }

  startCreate() {
    this.editMode = true;
    this.editing = null;
    this.formData = { name: '', subject: '', body: '', documentType: '' };
    this.previewHtml = '';
  }

  startEdit(t: any) {
    this.editMode = true;
    this.editing = t;
    this.formData = { ...t };
    this.previewHtml = '';
  }

  cancelEdit() {
    this.editMode = false;
    this.editing = null;
    this.previewHtml = '';
  }

  saveTemplate() {
    if (this.editing) {
      this.emailTemplateService.update(this.editing.id, this.formData).subscribe({
        next: () => { this.toaster.success('::SuccessfullyUpdated'); this.cancelEdit(); this.loadData(); }
      });
    } else {
      this.emailTemplateService.create(this.formData).subscribe({
        next: () => { this.toaster.success('::SuccessfullyCreated'); this.cancelEdit(); this.loadData(); }
      });
    }
  }

  previewTemplate() {
    if (!this.editing) return;
    const sampleVars: Record<string, string> = {
      customer: 'Sample Customer Sdn Bhd',
      invoice_no: 'SI-2026-00001',
      amount: '5,000.00',
      company_name: 'My Company',
      due_date: '2026-08-15',
      days: '30'
    };
    this.emailTemplateService.preview(this.editing.id, sampleVars).subscribe({
      next: res => { this.previewSubject = res.subject ?? ''; this.previewHtml = res.body ?? ''; }
    });
  }

  deleteTemplate(id: string) {
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.emailTemplateService.delete(id).subscribe({
        next: () => this.loadData(),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }
}
