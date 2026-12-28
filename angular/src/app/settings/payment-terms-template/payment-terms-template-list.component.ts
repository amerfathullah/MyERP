import { Component, inject, signal, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule, ReactiveFormsModule, FormBuilder, Validators, FormArray } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { PaymentTermsTemplateService } from '../../proxy/accounting/payment-terms-template.service';
import { Confirmation, ToasterService , ConfirmationService } from '@abp/ng.theme.shared';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  standalone: true,
  selector: 'app-payment-terms-template-list',
  imports: [CommonModule, FormsModule, ReactiveFormsModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="container-fluid my-3">
      <div class="card">
        <div class="card-header d-flex justify-content-between align-items-center">
          <h5 class="mb-0"><i class="fas fa-file-contract me-2"></i>{{ '::PaymentTermsTemplates' | abpLocalization }}</h5>
          <button class="btn btn-primary btn-sm" (click)="openNewForm()">
            <i class="fas fa-plus me-1"></i>{{ '::New' | abpLocalization }}
          </button>
        </div>
        <div class="card-body">
          @if (showForm) {
            <div class="border rounded p-3 mb-3 bg-light">
              <form [formGroup]="form" (ngSubmit)="save()">
                <div class="row g-2 mb-2">
                  <div class="col-md-6">
                    <label class="form-label">{{ '::Name' | abpLocalization }}</label>
                    <input class="form-control form-control-sm" formControlName="name" />
                  </div>
                </div>
                <div class="d-flex justify-content-between align-items-center mt-2 mb-1">
                  <h6 class="mb-0">{{ '::Terms' | abpLocalization }}</h6>
                  <span class="badge" [class.bg-success]="totalPortion() === 100" [class.bg-danger]="totalPortion() !== 100">
                    {{ '::Total' | abpLocalization }}: {{ totalPortion() | number:'1.0-2' }}%
                  </span>
                </div>
                <table class="table table-sm">
                  <thead><tr>
                    <th>{{ '::DueDate' | abpLocalization }} ({{ '::DaysLower' | abpLocalization }})</th>
                    <th>{{ '::Portion' | abpLocalization }} (%)</th>
                    <th>{{ '::Description' | abpLocalization }}</th>
                    <th></th>
                  </tr></thead>
                  <tbody>
                    @for (term of termsArray.controls; track term) {
                      <tr [formGroup]="$any(term)">
                        <td><input class="form-control form-control-sm" type="number" min="0" formControlName="creditDays" /></td>
                        <td><input class="form-control form-control-sm" type="number" min="0.01" max="100" step="0.01" formControlName="invoicePortion" /></td>
                        <td><input class="form-control form-control-sm" type="text" formControlName="description" /></td>
                        <td><button type="button" class="btn btn-outline-danger btn-sm" (click)="removeTerm($index)"><i class="fas fa-times"></i></button></td>
                      </tr>
                    }
                  </tbody>
                </table>
                <button type="button" class="btn btn-outline-secondary btn-sm me-2" (click)="addTerm()"><i class="fas fa-plus me-1"></i>{{ '::AddTerm' | abpLocalization }}</button>
                <button type="submit" class="btn btn-primary btn-sm me-2"><i class="fas fa-save me-1"></i>{{ '::Save' | abpLocalization }}</button>
                <button type="button" class="btn btn-outline-secondary btn-sm" (click)="cancelForm()">{{ '::Cancel' | abpLocalization }}</button>
              </form>
            </div>
          }
          @if (items().length === 0) {
            <div class="text-center text-muted py-4">
              <i class="fas fa-file-contract fa-2x mb-2"></i>
              <p>{{ '::NoPaymentTermsTemplatesYet' | abpLocalization }}</p>
            </div>
          } @else {
            <table class="table table-hover table-sm">
              <thead><tr>
                <th>{{ '::Name' | abpLocalization }}</th>
                <th>{{ '::Terms' | abpLocalization }}</th>
                <th></th>
              </tr></thead>
              <tbody>
                @for (item of items(); track item.id) {
                  <tr>
                    <td>{{ item.name }}</td>
                    <td>{{ item.terms?.length || 0 }} {{ '::TermsLower' | abpLocalization }}</td>
                    <td class="text-end">
                      <button class="btn btn-outline-primary btn-sm me-1" (click)="edit(item)"><i class="fas fa-edit"></i></button>
                      <button class="btn btn-outline-danger btn-sm" (click)="remove(item.id)"><i class="fas fa-trash"></i></button>
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          }
        </div>
      </div>
    </div>
  `
})
export class PaymentTermsTemplateListComponent implements OnInit {
  private pttService = inject(PaymentTermsTemplateService);
  private confirmation = inject(ConfirmationService);
  private fb = inject(FormBuilder);
  private toaster = inject(ToasterService);

  items = signal<any[]>([]);
  showForm = false;
  editingId: string | null = null;
  form = this.fb.group({
    name: ['', Validators.required],
  });
  termsArray = new FormArray<any>([]);

  ngOnInit() { this.load(); }

  load() {
    this.pttService.getList({ skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe({
      next: res => this.items.set(res.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  openNewForm() {
    this.editingId = null;
    this.form.reset({ name: '' });
    this.termsArray.clear();
    this.addTerm();
    this.showForm = true;
  }

  edit(item: any) {
    this.editingId = item.id ?? null;
    this.form.patchValue({ name: item.name ?? '' });
    this.termsArray.clear();
    for (const term of item.terms ?? []) {
      this.termsArray.push(this.fb.group({
        creditDays: [term.creditDays ?? 0, [Validators.min(0)]],
        invoicePortion: [term.invoicePortion ?? 0, [Validators.min(0.01), Validators.max(100)]],
        description: [term.description ?? ''],
      }));
    }
    if (this.termsArray.length === 0) this.addTerm();
    this.showForm = true;
  }

  cancelForm() {
    this.showForm = false;
    this.editingId = null;
  }

  addTerm() {
    const remaining = Math.max(0, Math.round((100 - this.totalPortion()) * 100) / 100);
    this.termsArray.push(this.fb.group({
      creditDays: [30, [Validators.min(0)]],
      invoicePortion: [remaining || 100, [Validators.min(0.01), Validators.max(100)]],
      description: [''],
    }));
  }

  removeTerm(i: number) { this.termsArray.removeAt(i); }

  totalPortion(): number {
    return Math.round(
      this.termsArray.controls.reduce((sum, ctrl) => sum + (Number(ctrl.value?.invoicePortion) || 0), 0) * 100
    ) / 100;
  }

  save() {
    if (!this.form.valid) return;
    const trimmedName = (this.form.value.name ?? '').trim();
    if (!trimmedName) {
      this.toaster.error('::RequiredField');
      return;
    }

    const dto = {
      name: trimmedName,
      terms: this.termsArray.value.map((t: any) => ({
        creditDays: Number(t.creditDays ?? 0),
        invoicePortion: Number(t.invoicePortion ?? 0),
        description: (t.description ?? '').trim() || null,
      })),
    };
    const req$ = this.editingId
      ? this.pttService.update(this.editingId, dto as any)
      : this.pttService.create(dto as any);
    req$.subscribe({
      next: () => {
        this.toaster.success(this.editingId ? '::SuccessfullyUpdated' : '::SuccessfullySaved');
        this.showForm = false;
        this.editingId = null;
        this.termsArray.clear();
        this.form.reset();
        this.load();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  remove(id: string) {
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.pttService.delete(id).subscribe({
        next: () => this.load(),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }
}
