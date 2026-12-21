import { Component, inject, OnInit, signal, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormBuilder } from '@angular/forms';
import { Router, RouterModule } from '@angular/router';
import { LocalizationPipe } from '@abp/ng.core';
import { ShipmentService } from '../../proxy/crm/shipment.service';
import { CompanyService } from '../../proxy/core/company.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { DeliveryNoteService } from '../../proxy/sales/delivery-note.service';
import { ToasterService } from '@abp/ng.theme.shared';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

export interface ShipmentPartyOption {
  id: string;
  name: string;
}

@Component({
  selector: 'app-shipment-form',
  standalone: true,
  imports: [AutoValidationDirective, SaveShortcutDirective, CommonModule, ReactiveFormsModule, RouterModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="container-fluid">
      <div class="card">
        <div class="card-header">
          <h5 class="mb-0"><i class="fas fa-truck me-2"></i>{{ '::NewShipment' | abpLocalization }}</h5>
        </div>
        <div class="card-body">
          <form [formGroup]="form" (ngSubmit)="save()" (appSaveShortcut)="save()">
            <div class="row">
              <div class="col-md-3 mb-3">
                <label class="form-label">{{ '::PickupFrom' | abpLocalization }}</label>
                <select class="form-select" formControlName="pickupFromType" (change)="onPickupTypeChange()">
                  <option value="">{{ '::Select' | abpLocalization }}</option>
                  <option value="Company">{{ '::Company' | abpLocalization }}</option>
                  <option value="Supplier">{{ '::Supplier' | abpLocalization }}</option>
                  <option value="Customer">{{ '::Customer' | abpLocalization }}</option>
                </select>
              </div>
              <div class="col-md-3 mb-3">
                <label class="form-label">{{ '::Party' | abpLocalization }}</label>
                <select class="form-select" formControlName="pickupFromId">
                  <option value="">{{ '::Select' | abpLocalization }}</option>
                  @for (opt of pickupOptions(); track opt.id) {
                    <option [value]="opt.id">{{ opt.name }}</option>
                  }
                </select>
              </div>
              <div class="col-md-3 mb-3">
                <label class="form-label">{{ '::DeliveryTo' | abpLocalization }}</label>
                <select class="form-select" formControlName="deliveryToType" (change)="onDeliveryTypeChange()">
                  <option value="">{{ '::Select' | abpLocalization }}</option>
                  <option value="Customer">{{ '::Customer' | abpLocalization }}</option>
                  <option value="Company">{{ '::Company' | abpLocalization }}</option>
                  <option value="Supplier">{{ '::Supplier' | abpLocalization }}</option>
                </select>
              </div>
              <div class="col-md-3 mb-3">
                <label class="form-label">{{ '::Party' | abpLocalization }}</label>
                <select class="form-select" formControlName="deliveryToId">
                  <option value="">{{ '::Select' | abpLocalization }}</option>
                  @for (opt of deliveryOptions(); track opt.id) {
                    <option [value]="opt.id">{{ opt.name }}</option>
                  }
                </select>
              </div>
            </div>

            <div class="row">
              <div class="col-md-4 mb-3">
                <label class="form-label">{{ '::PickupDate' | abpLocalization }}</label>
                <input type="date" class="form-control" formControlName="pickupDate" />
              </div>
              <div class="col-md-4 mb-3">
                <label class="form-label">{{ '::Carrier' | abpLocalization }}</label>
                <input type="text" class="form-control" formControlName="carrier" />
              </div>
              <div class="col-md-4 mb-3">
                <label class="form-label">{{ '::CarrierService' | abpLocalization }}</label>
                <input type="text" class="form-control" formControlName="carrierService" />
              </div>
            </div>

            <div class="row">
              <div class="col-md-3 mb-3">
                <label class="form-label">{{ '::NetWeight' | abpLocalization }}</label>
                <input type="number" class="form-control" formControlName="totalNetWeight" min="0" step="0.01" />
              </div>
              <div class="col-md-3 mb-3">
                <label class="form-label">{{ '::GrossWeight' | abpLocalization }}</label>
                <input type="number" class="form-control" formControlName="totalGrossWeight" min="0" step="0.01" />
              </div>
              <div class="col-md-2 mb-3">
                <label class="form-label">{{ '::WeightUom' | abpLocalization }}</label>
                <select class="form-select" formControlName="weightUom">
                  <option value="Kg">Kg</option>
                  <option value="Gram">Gram</option>
                  <option value="Lb">Lb</option>
                </select>
              </div>
              <div class="col-md-2 mb-3">
                <label class="form-label">{{ '::ValueOfGoods' | abpLocalization }}</label>
                <input type="number" class="form-control" formControlName="valueOfGoods" min="0" step="0.01" />
              </div>
              <div class="col-md-2 mb-3">
                <label class="form-label">{{ '::Currency' | abpLocalization }}</label>
                <input type="text" class="form-control" formControlName="currencyCode" maxlength="3" />
              </div>
            </div>

            @if (deliveryNotes().length > 0) {
              <div class="mb-3">
                <label class="form-label">{{ '::DeliveryNotes' | abpLocalization }}</label>
                <select class="form-select" formControlName="deliveryNoteId">
                  <option value="">{{ '::Select' | abpLocalization }}</option>
                  @for (dn of deliveryNotes(); track dn.id) {
                    <option [value]="dn.id">{{ dn.name }}</option>
                  }
                </select>
              </div>
            }

            <div class="mb-3">
              <label class="form-label">{{ '::Notes' | abpLocalization }}</label>
              <textarea class="form-control" formControlName="notes" rows="3"></textarea>
            </div>

            <div class="d-flex gap-2">
              <button type="submit" class="btn btn-primary" [disabled]="form.invalid || saving()">
                <i class="fas fa-save me-1"></i>{{ '::Save' | abpLocalization }}
              </button>
              <a routerLink="/sales/shipments" class="btn btn-outline-secondary">{{ '::Cancel' | abpLocalization }}</a>
            </div>
          </form>
        </div>
      </div>
    </div>
  `
})
export class ShipmentFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private shipmentService = inject(ShipmentService);
  private companyService = inject(CompanyService);
  private customerService = inject(CustomerService);
  private supplierService = inject(SupplierService);
  private deliveryNoteService = inject(DeliveryNoteService);
  private router = inject(Router);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);

  saving = signal(false);
  companies = signal<ShipmentPartyOption[]>([]);
  customers = signal<ShipmentPartyOption[]>([]);
  suppliers = signal<ShipmentPartyOption[]>([]);
  deliveryNotes = signal<ShipmentPartyOption[]>([]);
  pickupType = signal('Company');
  deliveryType = signal('Customer');

  pickupOptions = computed(() => this.resolvePartyOptions(this.pickupType()));
  deliveryOptions = computed(() => this.resolvePartyOptions(this.deliveryType()));

  form = this.fb.group({
    pickupFromType: ['Company'],
    pickupFromId: [''],
    deliveryToType: ['Customer'],
    deliveryToId: [''],
    deliveryNoteId: [''],
    pickupDate: [''],
    carrier: [''],
    carrierService: [''],
    totalNetWeight: [0],
    totalGrossWeight: [0],
    weightUom: ['Kg'],
    valueOfGoods: [0],
    currencyCode: [this.companyContext.currentCurrency?.() || 'MYR'],
    notes: ['']
  });

  ngOnInit(): void {
    const cid = this.companyContext.currentCompanyId();
    if (cid) {
      this.form.patchValue({
        currencyCode: this.companyContext.currentCurrency?.() || 'MYR',
        pickupFromId: cid,
      });
    }
    this.loadLookups(cid ?? undefined);
  }

  private loadLookups(companyId?: string): void {
    this.companyService.getList({ maxResultCount: 100 }).subscribe({
      next: res => this.companies.set((res.items ?? []).map(c => ({ id: c.id ?? '', name: c.name ?? '' })).filter(x => x.id)),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
    this.customerService.getList({ maxResultCount: 200 }).subscribe({
      next: res => this.customers.set((res.items ?? []).map(c => ({ id: c.id ?? '', name: c.name ?? '' })).filter(x => x.id)),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
    this.supplierService.getList({ maxResultCount: 200 }).subscribe({
      next: res => this.suppliers.set((res.items ?? []).map(s => ({ id: s.id ?? '', name: s.name ?? '' })).filter(x => x.id)),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
    this.deliveryNoteService.getList({ maxResultCount: 200, companyId }).subscribe({
      next: res => this.deliveryNotes.set((res.items ?? []).map(d => ({ id: d.id ?? '', name: d.deliveryNumber ?? d.id ?? '' })).filter(x => x.id)),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  resolvePartyOptions(partyType: string): ShipmentPartyOption[] {
    if (partyType === 'Company') return this.companies();
    if (partyType === 'Customer') return this.customers();
    if (partyType === 'Supplier') return this.suppliers();
    return [];
  }

  onPickupTypeChange(): void {
    const nextType = this.form.get('pickupFromType')?.value ?? '';
    this.pickupType.set(nextType);
    // Per ERPNext PR #70265: default to current company without requiring User read permission
    const defaultId = nextType === 'Company' ? (this.companyContext.currentCompanyId() ?? '') : '';
    this.form.patchValue({ pickupFromId: defaultId });
  }

  onDeliveryTypeChange(): void {
    const nextType = this.form.get('deliveryToType')?.value ?? '';
    this.deliveryType.set(nextType);
    const defaultId = nextType === 'Company' ? (this.companyContext.currentCompanyId() ?? '') : '';
    this.form.patchValue({ deliveryToId: defaultId });
  }

  save(): void {
    if (this.form.invalid || this.saving()) return;
    this.saving.set(true);
    const raw = this.form.getRawValue();
    const dto = {
      companyId: this.companyContext.currentCompanyId(),
      pickupFromType: raw.pickupFromType || undefined,
      pickupFromId: raw.pickupFromId || undefined,
      deliveryToType: raw.deliveryToType || undefined,
      deliveryToId: raw.deliveryToId || undefined,
      deliveryNoteIds: raw.deliveryNoteId ? [raw.deliveryNoteId] : undefined,
      pickupDate: raw.pickupDate || undefined,
      carrier: raw.carrier || undefined,
      carrierService: raw.carrierService || undefined,
      totalNetWeight: raw.totalNetWeight || undefined,
      totalGrossWeight: raw.totalGrossWeight || undefined,
      weightUom: raw.weightUom || undefined,
      valueOfGoods: raw.valueOfGoods || undefined,
      currencyCode: raw.currencyCode || 'MYR',
      notes: raw.notes || undefined
    };
    this.shipmentService.create(dto as any).subscribe({
      next: (result) => {
        this.form.markAsPristine();
        this.toaster.success('::SuccessfullyCreated');
        this.router.navigate(['/sales/shipments', result.id]);
      },
      error: (err) => { this.saving.set(false); this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveShipment')); }
    });
  }

  hasUnsavedChanges(): boolean { return this.form.dirty; }
}
