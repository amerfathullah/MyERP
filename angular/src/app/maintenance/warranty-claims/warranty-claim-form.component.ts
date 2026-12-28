import { Component, inject, OnInit, signal, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { FormBuilder, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { WarrantyClaimService } from '../../proxy/maintenance/warranty-claim.service';
import type { CreateWarrantyClaimDto, UpdateWarrantyClaimDto } from '../../proxy/maintenance/models';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SalesInvoiceService } from '../../proxy/sales/sales-invoice.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { SerialNoService } from '../../proxy/inventory/serial-no.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-warranty-claim-form',
  standalone: true,
  imports: [CommonModule, RouterModule, ReactiveFormsModule, LocalizationPipe, BreadcrumbComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <app-breadcrumb />
    <div class="card">
      <div class="card-header d-flex justify-content-between align-items-center">
        <h5 class="mb-0">
          {{ (isEditMode() ? '::EditWarrantyClaim' : '::NewWarrantyClaim') | abpLocalization }}
          @if (claimNumber()) {
            <span class="text-muted ms-2 small">{{ claimNumber() }}</span>
          }
        </h5>
        @if (computedWarrantyStatus(); as status) {
          <span class="badge" [class]="getWarrantyBadgeClass(status)">{{ status }}</span>
        }
      </div>
      <div class="card-body">
        @if (isLoading()) {
          <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
        } @else {
          @if (serialOwnershipWarning(); as warning) {
            <div class="alert alert-warning d-flex align-items-start gap-2 mb-3" role="alert">
              <i class="fa fa-exclamation-triangle mt-1"></i>
              <div>
                <strong>{{ '::SerialNoOwnershipWarning' | abpLocalization }}:</strong>
                {{ warning }}
              </div>
            </div>
          }

          <form [formGroup]="form" (ngSubmit)="save()">
            <div class="row mb-3">
              <div class="col-md-6">
                <label class="form-label">{{ '::Customer' | abpLocalization }} *</label>
                <select class="form-select" formControlName="customerId" (change)="onCustomerOrDateChange()">
                  <option value="">{{ '::SelectCustomer' | abpLocalization }}</option>
                  @for (c of customers(); track c.id) {
                    <option [value]="c.id">{{ c.name || c.customerName }}</option>
                  }
                </select>
                @if (form.get('customerId')?.invalid && form.get('customerId')?.touched) {
                  <div class="text-danger small mt-1">{{ '::RequiredField' | abpLocalization }}</div>
                }
              </div>
              <div class="col-md-6">
                <label class="form-label">{{ '::Item' | abpLocalization }} *</label>
                <select class="form-select" formControlName="itemId" (change)="onItemChange()">
                  <option value="">{{ '::SelectItem' | abpLocalization }}</option>
                  @for (item of items(); track item.id) {
                    <option [value]="item.id">{{ item.itemCode }} - {{ item.itemName }}</option>
                  }
                </select>
                @if (form.get('itemId')?.invalid && form.get('itemId')?.touched) {
                  <div class="text-danger small mt-1">{{ '::RequiredField' | abpLocalization }}</div>
                }
              </div>
            </div>

            <div class="row mb-3">
              <div class="col-md-4">
                <label class="form-label">{{ '::ComplaintDate' | abpLocalization }} *</label>
                <input type="date" class="form-control" formControlName="complaintDate" (change)="onCustomerOrDateChange()" />
                @if (form.get('complaintDate')?.invalid && form.get('complaintDate')?.touched) {
                  <div class="text-danger small mt-1">{{ '::RequiredField' | abpLocalization }}</div>
                }
              </div>
              <div class="col-md-4">
                <label class="form-label">{{ '::SerialNo' | abpLocalization }}</label>
                <select class="form-select" formControlName="serialNoId" (change)="onSerialNoChange()">
                  <option value="">{{ '::SelectSerialNo' | abpLocalization }}</option>
                  @for (s of serialNumbers(); track s.id) {
                    <option [value]="s.id">{{ s.serialNumber }}</option>
                  }
                </select>
              </div>
              <div class="col-md-4">
                <label class="form-label">{{ '::SalesInvoice' | abpLocalization }}</label>
                <select class="form-select" formControlName="salesInvoiceId">
                  <option value="">—</option>
                  @for (inv of salesInvoices(); track inv.id) {
                    <option [value]="inv.id">{{ inv.invoiceNumber }}</option>
                  }
                </select>
              </div>
            </div>

            <div class="row mb-3">
              <div class="col-md-6">
                <label class="form-label">{{ '::WarrantyExpiryDate' | abpLocalization }}</label>
                <input type="date" class="form-control" formControlName="warrantyExpiryDate" (change)="recomputeStatusSignal()" />
              </div>
              <div class="col-md-6">
                <label class="form-label">{{ '::AmcExpiryDate' | abpLocalization }}</label>
                <input type="date" class="form-control" formControlName="amcExpiryDate" (change)="recomputeStatusSignal()" />
              </div>
            </div>

            <div class="mb-3">
              <label class="form-label">{{ '::Complaint' | abpLocalization }}</label>
              <textarea class="form-control" rows="4" formControlName="complaint" [placeholder]="'::Placeholder:DescribeComplaintOrIssue' | abpLocalization"></textarea>
            </div>

            <div class="d-flex justify-content-end gap-2 mt-4">
              <button type="button" class="btn btn-outline-secondary" [routerLink]="cancelRoute()">
                {{ '::Cancel' | abpLocalization }}
              </button>
              <button type="submit" class="btn btn-primary" [disabled]="form.invalid || isSaving()">
                @if (isSaving()) {
                  <i class="fa fa-spinner fa-spin me-1"></i>
                }
                {{ '::Save' | abpLocalization }}
              </button>
            </div>
          </form>
        }
      </div>
    </div>
  `
})
export class WarrantyClaimFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private claimService = inject(WarrantyClaimService);
  private customerService = inject(CustomerService);
  private salesInvoiceService = inject(SalesInvoiceService, { optional: true });
  private itemService = inject(ItemService);
  private serialNoService = inject(SerialNoService);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);

  customers = signal<any[]>([]);
  items = signal<any[]>([]);
  serialNumbers = signal<any[]>([]);
  salesInvoices = signal<any[]>([]);
  isSaving = signal(false);
  isLoading = signal(false);
  editId = signal<string | null>(null);
  claimNumber = signal<string | null>(null);
  serialOwnershipWarning = signal<string | null>(null);
  statusTick = signal(0);

  isEditMode = computed(() => !!this.editId());
  cancelRoute = computed(() =>
    this.editId() ? ['/maintenance/warranty-claims', this.editId()] : ['/maintenance/warranty-claims']
  );

  computedWarrantyStatus = computed(() => {
    this.statusTick();
    const complaintDate = this.form.get('complaintDate')?.value;
    const warrantyExpiry = this.form.get('warrantyExpiryDate')?.value;
    const amcExpiry = this.form.get('amcExpiryDate')?.value;
    if (!complaintDate) return null;
    if (warrantyExpiry && warrantyExpiry >= complaintDate) return 'Under Warranty';
    if (amcExpiry && amcExpiry >= complaintDate) return 'Under AMC';
    if (amcExpiry && amcExpiry < complaintDate) return 'Out of AMC';
    if (warrantyExpiry && warrantyExpiry < complaintDate) return 'Out of Warranty';
    return null;
  });

  form: FormGroup = this.fb.group({
    companyId: ['', Validators.required],
    customerId: ['', Validators.required],
    itemId: ['', Validators.required],
    serialNoId: [''],
    salesInvoiceId: [''],
    complaintDate: [todayLocalDate(), Validators.required],
    warrantyExpiryDate: [''],
    amcExpiryDate: [''],
    complaint: ['']
  });

  ngOnInit() {
    const id = this.route.snapshot.paramMap.get('id');
    const contextCompanyId = this.companyContext.selectedCompanyId() || this.companyContext.currentCompanyId() || '';

    if (id) {
      this.editId.set(id);
      this.isLoading.set(true);
      this.claimService.get(id).subscribe({
        next: (claim) => {
          const companyId = claim.companyId || contextCompanyId;
          this.claimNumber.set(claim.claimNumber ?? null);
          this.serialOwnershipWarning.set(claim.serialNoOwnershipWarning ?? null);
          this.loadLookups(companyId);
          this.form.patchValue({
            companyId,
            customerId: claim.customerId ?? '',
            itemId: claim.itemId ?? '',
            serialNoId: claim.serialNoId ?? '',
            salesInvoiceId: claim.salesInvoiceId ?? '',
            complaintDate: this.toDateInput(claim.complaintDate) || todayLocalDate(),
            warrantyExpiryDate: this.toDateInput(claim.warrantyExpiryDate),
            amcExpiryDate: this.toDateInput(claim.amcExpiryDate),
            complaint: claim.complaint ?? '',
          });
          this.form.markAsPristine();
          if (claim.itemId) {
            this.loadSerialNumbers(claim.itemId);
          }
          this.recomputeStatusSignal();
          this.isLoading.set(false);
        },
        error: (err) => {
          this.isLoading.set(false);
          this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoad'));
        }
      });
    } else {
      this.form.patchValue({ companyId: contextCompanyId });
      this.loadLookups(contextCompanyId);
    }
  }

  hasUnsavedChanges(): boolean {
    return this.form.dirty && !this.isSaving();
  }

  private loadLookups(companyId: string) {
    const onLookupError = (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));

    this.customerService.getList({ maxResultCount: 1000, skipCount: 0 } as any).subscribe({
      next: (res: any) => this.customers.set(res.items || []),
      error: onLookupError,
    });

    this.itemService.getList({ companyId: companyId || undefined, maxResultCount: 1000, skipCount: 0 } as any).subscribe({
      next: (res: any) => this.items.set(res.items || []),
      error: onLookupError,
    });

    this.salesInvoiceService?.getList({ maxResultCount: 200, skipCount: 0, companyId: companyId || undefined } as any).subscribe({
      next: (res: any) => this.salesInvoices.set(res.items || []),
      error: onLookupError,
    });
  }

  onItemChange() {
    const itemId = this.form.get('itemId')?.value;
    this.form.patchValue({ serialNoId: '' });
    this.serialOwnershipWarning.set(null);
    if (!itemId) {
      this.serialNumbers.set([]);
      return;
    }
    this.loadSerialNumbers(itemId);
  }

  private loadSerialNumbers(itemId: string) {
    this.serialNoService.getList({ maxResultCount: 200, skipCount: 0, itemId } as any).subscribe({
      next: (res: any) => this.serialNumbers.set(res.items || []),
      error: (err: any) => {
        this.serialNumbers.set([]);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  onSerialNoChange() {
    const serialNoId = this.form.get('serialNoId')?.value;
    if (!serialNoId) {
      this.serialOwnershipWarning.set(null);
      return;
    }

    const customerId = this.form.get('customerId')?.value || undefined;
    const complaintDate = this.form.get('complaintDate')?.value || undefined;

    this.claimService.getSerialNoDefaults(serialNoId, customerId, complaintDate).subscribe({
      next: (defaults) => {
        if (!defaults) return;
        const patch: Record<string, any> = {};
        if (defaults.warrantyExpiryDate) {
          patch['warrantyExpiryDate'] = this.toDateInput(defaults.warrantyExpiryDate);
        }
        if (defaults.amcExpiryDate) {
          patch['amcExpiryDate'] = this.toDateInput(defaults.amcExpiryDate);
        }
        if (!this.form.get('customerId')?.value && defaults.customerId) {
          patch['customerId'] = defaults.customerId;
        }
        if (!this.form.get('itemId')?.value && defaults.itemId) {
          patch['itemId'] = defaults.itemId;
        }
        if (Object.keys(patch).length > 0) {
          this.form.patchValue(patch);
        }
        this.serialOwnershipWarning.set(defaults.serialNoOwnershipWarning ?? null);
        this.recomputeStatusSignal();
      },
      error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  onCustomerOrDateChange() {
    this.recomputeStatusSignal();
    const serialNoId = this.form.get('serialNoId')?.value;
    if (!serialNoId) return;

    const customerId = this.form.get('customerId')?.value || undefined;
    const complaintDate = this.form.get('complaintDate')?.value || undefined;
    this.claimService.getSerialNoDefaults(serialNoId, customerId, complaintDate).subscribe({
      next: (defaults) => {
        this.serialOwnershipWarning.set(defaults?.serialNoOwnershipWarning ?? null);
      },
      error: () => { /* ignore transient lookup failure */ }
    });
  }

  recomputeStatusSignal() {
    this.statusTick.update(n => n + 1);
  }

  getWarrantyBadgeClass(status: string): string {
    switch (status) {
      case 'Under Warranty': return 'bg-success';
      case 'Under AMC': return 'bg-info';
      case 'Out of Warranty':
      case 'Out of AMC': return 'bg-warning text-dark';
      default: return 'bg-secondary';
    }
  }

  save() {
    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }

    this.isSaving.set(true);
    const val = this.form.value;

    const id = this.editId();
    if (id) {
      const updateDto: UpdateWarrantyClaimDto = {
        customerId: val.customerId,
        itemId: val.itemId,
        serialNoId: val.serialNoId || null,
        salesInvoiceId: val.salesInvoiceId || null,
        complaintDate: val.complaintDate,
        warrantyExpiryDate: val.warrantyExpiryDate || null,
        amcExpiryDate: val.amcExpiryDate || null,
        complaint: val.complaint || null
      };

      this.claimService.update(id, updateDto).subscribe({
        next: (res) => {
          this.form.markAsPristine();
          this.toaster.success('::WarrantyClaimUpdatedSuccessfully');
          this.router.navigate(['/maintenance/warranty-claims', res.id || id]);
        },
        error: (err) => {
          this.isSaving.set(false);
          this.toaster.error(extractAbpErrorMessage(err, '::FailedToUpdateWarrantyClaim'));
        }
      });
      return;
    }

    const createDto: CreateWarrantyClaimDto = {
      companyId: val.companyId,
      customerId: val.customerId,
      itemId: val.itemId,
      serialNoId: val.serialNoId || null,
      salesInvoiceId: val.salesInvoiceId || null,
      complaintDate: val.complaintDate,
      warrantyExpiryDate: val.warrantyExpiryDate || null,
      amcExpiryDate: val.amcExpiryDate || null,
      complaint: val.complaint || null
    };

    this.claimService.create(createDto).subscribe({
      next: (res) => {
        this.form.markAsPristine();
        this.toaster.success('::WarrantyClaimCreatedSuccessfully');
        this.router.navigate(['/maintenance/warranty-claims', res.id]);
      },
      error: (err) => {
        this.isSaving.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToCreateWarrantyClaim'));
      }
    });
  }

  private toDateInput(value?: string | null): string {
    if (!value) return '';
    return value.length >= 10 ? value.substring(0, 10) : value;
  }
}
