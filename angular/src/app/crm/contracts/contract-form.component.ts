import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { FormBuilder, FormGroup, FormsModule, ReactiveFormsModule, Validators } from '@angular/forms';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { ContractService } from '../../proxy/crm/contract.service';
import { ContractTemplateService } from '../../proxy/crm/contract-template.service';
import type { ContractTemplateDto } from '../../proxy/crm/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ToasterService } from '@abp/ng.theme.shared';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

@Component({
  selector: 'app-contract-form',
  standalone: true,
  imports: [CommonModule, RouterModule, FormsModule, ReactiveFormsModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header">
        <h5 class="mb-0">{{ (isEditMode ? 'MyERP::EditContract' : 'MyERP::NewContract') | abpLocalization }}</h5>
      </div>
      <div class="card-body">
        <form [formGroup]="form" (ngSubmit)="save()">
          <div class="row mb-3">
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::ContractNumber' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="contractNumber" />
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::PartyType' | abpLocalization }} *</label>
              <select class="form-select" formControlName="partyType">
                <option value="Customer">{{ 'MyERP::Customer' | abpLocalization }}</option>
                <option value="Supplier">{{ 'MyERP::Supplier' | abpLocalization }}</option>
              </select>
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::Party' | abpLocalization }}</label>
              <select class="form-select" formControlName="partyId">
                <option value="">{{ '::Select' | abpLocalization }}</option>
                @for (p of parties(); track p.id) {
                  <option [value]="p.id">{{ p.name }}</option>
                }
              </select>
            </div>
          </div>

          <div class="row mb-3">
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::StartDate' | abpLocalization }} *</label>
              <input type="date" class="form-control" formControlName="startDate" />
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::EndDate' | abpLocalization }}</label>
              <input type="date" class="form-control" formControlName="endDate" />
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::ContractValue' | abpLocalization }}</label>
              <input type="number" class="form-control" formControlName="contractValue" step="0.01" />
            </div>
          </div>

          <div class="row mb-3">
            <div class="col-md-8">
              <label class="form-label">{{ 'MyERP::ContractTemplate' | abpLocalization }}</label>
              <div class="input-group mb-2">
                <select class="form-select" [ngModel]="selectedTemplateId()" (ngModelChange)="selectedTemplateId.set($event)" [ngModelOptions]="{ standalone: true }">
                  <option value="">{{ '::SelectTemplate' | abpLocalization }}</option>
                  @for (t of templates(); track t.id) {
                    <option [value]="t.id">{{ t.title }}</option>
                  }
                </select>
                <button
                  type="button"
                  class="btn btn-outline-primary"
                  (click)="applyTemplate()"
                  [disabled]="!selectedTemplateId() || isRenderingTemplate()">
                  @if (isRenderingTemplate()) { <span class="spinner-border spinner-border-sm me-1"></span> }
                  <i class="fa fa-file-lines me-1"></i>{{ '::ApplyTemplate' | abpLocalization }}
                </button>
              </div>
              <label class="form-label">{{ 'MyERP::ContractTerms' | abpLocalization }}</label>
              <textarea class="form-control" formControlName="notes" rows="4"></textarea>
            </div>
            <div class="col-md-4">
              <div class="form-check mt-4">
                <input type="checkbox" class="form-check-input" formControlName="isAutoRenewal" id="autoRenew" />
                <label class="form-check-label" for="autoRenew">{{ 'MyERP::AutoRenew' | abpLocalization }}</label>
              </div>
            </div>
          </div>

          <div class="row mb-3">
            <div class="col-md-4">
              <div class="form-check mt-4">
                <input type="checkbox" class="form-check-input" formControlName="requiresFulfilment" id="requiresFulfilment" />
                <label class="form-check-label" for="requiresFulfilment">{{ 'MyERP::RequiresFulfilment' | abpLocalization }}</label>
              </div>
            </div>
            @if (form.get('requiresFulfilment')!.value) {
              <div class="col-md-4">
                <label class="form-label">{{ 'MyERP::FulfilmentDeadline' | abpLocalization }}</label>
                <input type="date" class="form-control" formControlName="fulfilmentDeadline" />
              </div>
            }
          </div>

          <div class="d-flex justify-content-end gap-2">
            <a routerLink=".." class="btn btn-secondary">{{ 'MyERP::Cancel' | abpLocalization }}</a>
            <button type="submit" class="btn btn-primary" [disabled]="!form.valid || saving">
              {{ 'MyERP::Save' | abpLocalization }}
            </button>
          </div>
        </form>
      </div>
    </div>
  `,
})
export class ContractFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private service = inject(ContractService);
  private contractTemplateService = inject(ContractTemplateService);
  private l = inject(LocalizationService);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);
  private supplierService = inject(SupplierService);
  private customerService = inject(CustomerService);

  parties = signal<any[]>([]);
  templates = signal<ContractTemplateDto[]>([]);
  selectedTemplateId = signal('');
  isRenderingTemplate = signal(false);

  form!: FormGroup;
  saving = false;
  isEditMode = false;
  editId: string | null = null;

  ngOnInit() {
    this.form = this.fb.group({
      contractNumber: ['', Validators.required],
      partyType: ['Customer', Validators.required],
      partyId: [null],
      startDate: [todayLocalDate(), Validators.required],
      endDate: [null],
      contractValue: [null],
      notes: [''],
      isAutoRenewal: [false],
      requiresFulfilment: [false],
      fulfilmentDeadline: [null],
    });

    this.loadParties(this.form.get('partyType')!.value);
    this.form.get('partyType')!.valueChanges.subscribe(t => {
      this.form.patchValue({ partyId: null });
      this.loadParties(t);
    });

    this.contractTemplateService.getList({ maxResultCount: 100, skipCount: 0 }).subscribe({
      next: res => this.templates.set(res.items ?? []),
      error: (err: { error?: { error?: { message?: string } } }) =>
        this.toaster.error(extractAbpErrorMessage(err, '::LoadFailed')),
    });

    this.editId = this.route.snapshot.paramMap.get('id');
    if (this.editId) {
      this.isEditMode = true;
      this.service.get(this.editId).subscribe({
        next: (c) => {
          this.form.patchValue({
            contractNumber: c.contractNumber,
            partyType: c.partyType,
            partyId: c.partyId,
            startDate: c.startDate?.substring(0, 10),
            endDate: c.endDate?.substring(0, 10),
            contractValue: c.contractValue,
            notes: c.contractTerms ?? c.notes ?? '',
            isAutoRenewal: c.isAutoRenewal,
            requiresFulfilment: c.requiresFulfilment,
            fulfilmentDeadline: c.fulfilmentDeadline?.substring(0, 10),
          });
        },
        error: (err: { error?: { error?: { message?: string } } }) =>
          this.toaster.error(extractAbpErrorMessage(err, '::LoadFailed')),
      });
    }
  }

  private loadParties(type: string) {
    if (type === 'Supplier') {
      this.supplierService.getList({ skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe({
        next: (r: any) => this.parties.set(r.items ?? []),
        error: (err: { error?: { error?: { message?: string } } }) =>
          this.toaster.error(extractAbpErrorMessage(err, '::LoadFailed')),
      });
    } else {
      this.customerService.getList({ skipCount: 0, maxResultCount: 200 } as any).subscribe({
        next: (r: any) => this.parties.set(r.items ?? []),
        error: (err: { error?: { error?: { message?: string } } }) =>
          this.toaster.error(extractAbpErrorMessage(err, '::LoadFailed')),
      });
    }
  }

  applyTemplate(): void {
    const templateId = this.selectedTemplateId();
    if (!templateId || this.isRenderingTemplate()) return;

    this.isRenderingTemplate.set(true);
    const context = this.buildTemplateContext();
    this.contractTemplateService.renderContractTerms({ templateId, context }).subscribe({
      next: res => {
        this.isRenderingTemplate.set(false);
        this.form.patchValue({ notes: res.contractTerms ?? '' });
        const tpl = this.templates().find(t => t.id === templateId);
        if (tpl?.requiresFulfilment && !this.form.get('requiresFulfilment')!.value) {
          this.form.patchValue({ requiresFulfilment: true });
        }
        this.toaster.success(this.l.instant('::TemplateApplied'));
      },
      error: (err: any) => {
        this.isRenderingTemplate.set(false);
        this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::OperationFailed')));
      },
    });
  }

  buildTemplateContext(): Record<string, string> {
    const val = this.form.getRawValue();
    const party = this.parties().find(p => p.id === val.partyId);
    const partyName = party?.name ?? '';
    const contractValue = val.contractValue != null ? String(val.contractValue) : '';
    return {
      contract_number: val.contractNumber ?? '',
      contractNumber: val.contractNumber ?? '',
      party_type: val.partyType ?? '',
      partyType: val.partyType ?? '',
      party_name: partyName,
      partyName,
      start_date: val.startDate ?? '',
      startDate: val.startDate ?? '',
      end_date: val.endDate ?? '',
      endDate: val.endDate ?? '',
      contract_value: contractValue,
      contractValue,
    };
  }

  save() {
    if (!this.form.valid) return;
    this.saving = true;

    const payload = {
      ...this.form.value,
      companyId: this.companyContext.currentCompanyId(),
      contractTerms: this.form.value.notes || null,
      contractTemplateId: this.selectedTemplateId() || null,
    };

    const action$ = this.isEditMode
      ? this.service.update(this.editId!, payload)
      : this.service.create(payload);

    action$.subscribe({
      next: () => {
        this.toaster.success('MyERP::SuccessfullySaved');
        this.router.navigate(['../'], { relativeTo: this.route });
      },
      error: (err: any) => {
        this.saving = false;
        this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::OperationFailed')));
      },
    });
  }
}
