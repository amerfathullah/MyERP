import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { BlanketOrderService } from '../../proxy/sales/blanket-order.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-blanket-order-form',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::NewBlanketOrder' | abpLocalization">
      <div class="card"><div class="card-body">
        <div class="row g-3 mb-3">
          <div class="col-md-3">
            <label class="form-label">{{ '::Type' | abpLocalization }}</label>
            <select class="form-select" (ngModelChange)="isDirty=true; onTypeChange()" [(ngModel)]="form.orderType">
              <option value="Selling">{{ '::Selling' | abpLocalization }}</option>
              <option value="Buying">{{ '::Buying' | abpLocalization }}</option>
            </select>
          </div>
          <div class="col-md-3">
            <label class="form-label">{{ '::Party' | abpLocalization }}</label>
            <select class="form-select" (ngModelChange)="isDirty=true" [(ngModel)]="form.partyId">
              <option value="">-- {{ '::Select' | abpLocalization }} --</option>
              @for (p of parties(); track p.id) {
                <option [value]="p.id">{{ p.name }}</option>
              }
            </select>
          </div>
          <div class="col-md-3">
            <label class="form-label">{{ '::ValidFrom' | abpLocalization }}</label>
            <input type="date" class="form-control" (ngModelChange)="isDirty=true" [(ngModel)]="form.fromDate" />
          </div>
          <div class="col-md-3">
            <label class="form-label">{{ '::ValidUntil' | abpLocalization }}</label>
            <input type="date" class="form-control" (ngModelChange)="isDirty=true" [(ngModel)]="form.toDate" />
          </div>
          <div class="col-md-2">
            <label class="form-label">{{ '::Currency' | abpLocalization }}</label>
            <input type="text" class="form-control" maxlength="10" (ngModelChange)="onCurrencyChange($event)" [(ngModel)]="form.currency" />
          </div>
          <div class="col-md-2">
            <label class="form-label">{{ '::ExchangeRate' | abpLocalization }}</label>
            <input type="number" step="0.0001" min="0.0001" class="form-control" (ngModelChange)="isDirty=true" [(ngModel)]="form.exchangeRate" />
          </div>
        </div>

        <h6 class="mb-2">{{ '::Items' | abpLocalization }}</h6>
        <table class="table table-sm">
          <thead><tr><th>{{ '::Item' | abpLocalization }}</th><th>{{ '::UoM' | abpLocalization }}</th><th>{{ '::Quantity' | abpLocalization }}</th><th>{{ '::Rate' | abpLocalization }}</th><th></th></tr></thead>
          <tbody>
            @for (item of form.items; track $index) {
              <tr>
                <td>
                  <select class="form-select form-select-sm" (ngModelChange)="onItemSelect(item)" [(ngModel)]="item.itemId">
                    <option value="">-- {{ '::SelectItem' | abpLocalization }} --</option>
                    @for (i of availableItems(); track i.id) {
                      <option [value]="i.id">{{ i.itemCode }} — {{ i.itemName }}</option>
                    }
                  </select>
                </td>
                <td><input type="text" class="form-control form-control-sm" [(ngModel)]="item.stockUom" (ngModelChange)="isDirty=true" [placeholder]="'::Placeholder:UomShort' | abpLocalization" /></td>
                <td><input type="number" class="form-control form-control-sm" min="1" (ngModelChange)="isDirty=true" [(ngModel)]="item.qty" /></td>
                <td><input type="number" class="form-control form-control-sm" min="0" step="0.01" (ngModelChange)="isDirty=true" [(ngModel)]="item.rate" /></td>
                <td><button class="btn btn-sm btn-outline-danger" (click)="form.items.splice($index, 1); isDirty=true"><i class="fa fa-trash"></i></button></td>
              </tr>
            }
          </tbody>
        </table>
        <button class="btn btn-sm btn-outline-primary mb-3" (click)="addItem()">
          <i class="fa fa-plus me-1"></i>{{ '::AddItem' | abpLocalization }}
        </button>

        <div class="d-flex justify-content-end gap-2">
          <button class="btn btn-secondary" routerLink="/sales/blanket-orders">{{ '::Cancel' | abpLocalization }}</button>
          <button class="btn btn-primary" (click)="save()" [disabled]="saving"><i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}</button>
        </div>
      </div></div>
    </abp-page>
  `,
})
export class BlanketOrderFormComponent implements OnInit {
  private service = inject(BlanketOrderService);
  private router = inject(Router);
  private companyContext = inject(CompanyContextService);
  private customerService = inject(CustomerService);
  private supplierService = inject(SupplierService);
  private itemService = inject(ItemService);
  private toaster = inject(ToasterService);

  saving = false;
  isDirty = false;
  parties = signal<{ id: string; name: string }[]>([]);
  availableItems = signal<{ id: string; itemCode: string; itemName: string; stockUom?: string }[]>([]);

  form: any = {
    orderType: 'Selling', fromDate: '', toDate: '', partyId: '',
    currency: this.companyContext.currentCurrency() || 'MYR',
    exchangeRate: 1,
    items: [{ itemId: '', qty: 1, rate: 0, stockUom: '' }]
  };

  onCurrencyChange(value: string): void {
    this.isDirty = true;
    const trimmed = (value || '').trim().toUpperCase();
    this.form.currency = trimmed;
    const baseCurrency = (this.companyContext.currentCurrency() || 'MYR').toUpperCase();
    if (trimmed === baseCurrency) {
      this.form.exchangeRate = 1;
    }
  }

  ngOnInit(): void {
    this.loadParties();
    this.loadItems();
  }

  onTypeChange(): void { this.form.partyId = ''; this.loadParties(); }

  onItemSelect(item: any): void {
    const selected = this.availableItems().find(x => x.id === item.itemId);
    if (selected) {
      item.stockUom = selected.stockUom ?? '';
    }
    this.isDirty = true;
  }

  addItem(): void { this.form.items.push({ itemId: '', qty: 1, rate: 0, stockUom: '' }); this.isDirty = true; }

  save(): void {
    if (this.form.fromDate && this.form.toDate && this.form.toDate < this.form.fromDate) {
      this.toaster.error('::InvalidDateRange');
      return;
    }

    this.saving = true;
    const companyId = this.companyContext.currentCompanyId();
    const dto = {
      companyId,
      orderType: this.form.orderType,
      partyId: this.form.partyId || undefined,
      fromDate: this.form.fromDate,
      toDate: this.form.toDate,
      currency: (this.form.currency || this.companyContext.currentCurrency() || 'MYR').trim().toUpperCase(),
      exchangeRate: this.form.exchangeRate > 0 ? Number(this.form.exchangeRate) : 1,
      items: this.form.items
        .filter((i: any) => i.itemId)
        .map((i: any) => ({ itemId: i.itemId, qty: i.qty || 0, rate: i.rate || 0, stockUom: i.stockUom || undefined }))
    };
    this.service.create(dto).subscribe({
      next: () => { this.isDirty = false; this.router.navigate(['/sales/blanket-orders']); },
      error: (err) => {
        this.saving = false;
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveBlanketOrder'));
      }
    });
  }

  hasUnsavedChanges(): boolean { return this.isDirty && !this.saving; }

  private loadParties(): void {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    if (this.form.orderType === 'Selling') {
      this.customerService.getList({ companyId, maxResultCount: 200 } as any).subscribe(r =>
        this.parties.set((r.items ?? []).map((c: any) => ({ id: c.id, name: c.customerName ?? c.name })))
      );
    } else {
      this.supplierService.getList({ companyId, maxResultCount: 200 } as any).subscribe(r =>
        this.parties.set((r.items ?? []).map((s: any) => ({ id: s.id, name: s.supplierName ?? s.name })))
      );
    }
  }

  private loadItems(): void {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.itemService.getList({ companyId, maxResultCount: 500 } as any).subscribe(r =>
      this.availableItems.set((r.items ?? []).map((i: any) => ({ id: i.id, itemCode: i.itemCode, itemName: i.itemName, stockUom: i.stockUom })))
    );
  }
}