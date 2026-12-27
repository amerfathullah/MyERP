import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { SupplierQuotationService } from '../../proxy/purchasing/supplier-quotation.service';
import { MaterialRequestService } from '../../proxy/purchasing/material-request.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

@Component({
  selector: 'app-supplier-quotation-form',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::NewSupplierQuotation' | abpLocalization">
      <div class="card"><div class="card-body">
        <div class="row mb-3">
          <div class="col-md-4">
            <label class="form-label">{{ '::Supplier' | abpLocalization }}</label>
            <select class="form-select" (ngModelChange)="isDirty=true" [(ngModel)]="form.supplierId">
              <option value="">-- {{ '::Select' | abpLocalization }} --</option>
              @for (s of suppliers(); track s.id) {
                <option [value]="s.id">{{ s.name }}</option>
              }
            </select>
          </div>
          <div class="col-md-4">
            <label class="form-label">{{ '::Date' | abpLocalization }}</label>
            <input type="date" class="form-control" (ngModelChange)="isDirty=true" [(ngModel)]="form.transactionDate" />
          </div>
          <div class="col-md-4">
            <label class="form-label">{{ '::ValidTill' | abpLocalization }}</label>
            <input type="date" class="form-control" (ngModelChange)="isDirty=true" [(ngModel)]="form.validTill" />
          </div>
        </div>

        <h6 class="mb-2">{{ '::Items' | abpLocalization }}</h6>
        <table class="table table-sm">
          <thead><tr><th>{{ '::Item' | abpLocalization }}</th><th>{{ '::UOM' | abpLocalization }}</th><th>{{ '::Quantity' | abpLocalization }}</th><th>{{ '::Rate' | abpLocalization }}</th><th></th></tr></thead>
          <tbody>
            @for (item of form.items; track $index) {
              <tr>
                <td>
                  <select class="form-select form-select-sm" (ngModelChange)="isDirty=true" [(ngModel)]="item.itemId">
                    <option value="">-- {{ '::SelectItem' | abpLocalization }} --</option>
                    @for (i of availableItems(); track i.id) {
                      <option [value]="i.id">{{ i.itemCode }} — {{ i.itemName }}</option>
                    }
                  </select>
                </td>
                <td><input type="text" class="form-control form-control-sm" (ngModelChange)="isDirty=true" [(ngModel)]="item.uom" /></td>
                <td><input type="number" class="form-control form-control-sm" min="0" (ngModelChange)="isDirty=true" [(ngModel)]="item.qty" /></td>
                <td><input type="number" class="form-control form-control-sm" min="0" step="0.01" (ngModelChange)="isDirty=true" [(ngModel)]="item.rate" /></td>
                <td><button class="btn btn-sm btn-outline-danger" (click)="form.items.splice($index, 1); isDirty=true"><i class="fa fa-trash"></i></button></td>
              </tr>
            }
          </tbody>
        </table>
        <button class="btn btn-sm btn-outline-primary mb-3" (click)="addItem()">
          <i class="fa fa-plus me-1"></i>{{ '::AddItem' | abpLocalization }}
        </button>

        <div class="mb-3">
          <label class="form-label">{{ '::Notes' | abpLocalization }}</label>
          <textarea class="form-control" rows="2" (ngModelChange)="isDirty=true" [(ngModel)]="form.notes"></textarea>
        </div>

        <div class="d-flex justify-content-end gap-2">
          <button class="btn btn-secondary" routerLink="/purchasing/supplier-quotations">{{ '::Cancel' | abpLocalization }}</button>
          <button class="btn btn-primary" (click)="save()" [disabled]="saving"><i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}</button>
        </div>
      </div></div>
    </abp-page>
  `,
})
export class SupplierQuotationFormComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private supplierService = inject(SupplierService);
  private sqService = inject(SupplierQuotationService);
  private mrService = inject(MaterialRequestService, { optional: true });
  private router = inject(Router);
  private companyContext = inject(CompanyContextService);
  private itemService = inject(ItemService);
  private toaster = inject(ToasterService);

  saving = false;
  isDirty = false;
  suppliers = signal<{ id: string; name: string }[]>([]);
  availableItems = signal<{ id: string; itemCode: string; itemName: string }[]>([]);
  form: any = {
    transactionDate: todayLocalDate(),
    supplierId: '',
    validTill: '',
    currency: '',
    exchangeRate: 1,
    requestForQuotationId: null as string | null,
    notes: '',
    items: [{ itemId: '', itemName: '', uom: '', qty: 1, rate: 0 }]
  };

  ngOnInit() {
    this.companyContext.load?.();
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.supplierService.getList({ maxResultCount: 200 } as any).subscribe(r =>
      this.suppliers.set((r.items ?? []).map((s: any) => ({ id: s.id, name: s.supplierName ?? s.name })))
    );
    const amendFromId = this.route.snapshot?.queryParamMap?.get('amendFrom');
    const materialRequestId = this.route.snapshot?.queryParamMap?.get('materialRequestId');
    const itemIdParam = this.route.snapshot?.queryParamMap?.get('itemId');

    this.itemService.getList({ companyId, maxResultCount: 500 } as any).subscribe(r => {
      const items = (r.items ?? []).map((i: any) => ({ id: i.id, itemCode: i.itemCode, itemName: i.itemName, uom: i.uom ?? '' }));
      this.availableItems.set(items);
      if (!amendFromId && !materialRequestId && itemIdParam && this.form.items.length === 1 && !this.form.items[0].itemId) {
        const match = items.find((i: any) => i.id === itemIdParam);
        this.form.items[0] = {
          itemId: itemIdParam,
          itemName: match?.itemName ?? '',
          uom: match?.uom ?? '',
          qty: 1,
          rate: 0,
        };
      }
    });

    if (amendFromId) {
      this.sqService.get(amendFromId).subscribe({
        next: (source) => {
          this.form.supplierId = source.supplierId ?? '';
          this.form.transactionDate = source.transactionDate ? String(source.transactionDate).slice(0, 10) : todayLocalDate();
          this.form.validTill = source.validTill ? String(source.validTill).slice(0, 10) : '';
          this.form.currency = source.currency ?? '';
          this.form.exchangeRate = source.exchangeRate && source.exchangeRate > 0 ? source.exchangeRate : 1;
          this.form.requestForQuotationId = source.requestForQuotationId ?? null;
          this.form.notes = source.notes ?? '';
          this.form.items = (source.items && source.items.length > 0)
            ? source.items.map(it => ({
              itemId: it.itemId ?? '',
              itemName: it.itemName ?? '',
              uom: it.uom ?? '',
              qty: it.qty ?? 1,
              rate: it.rate ?? 0,
            }))
            : [{ itemId: '', itemName: '', uom: '', qty: 1, rate: 0 }];
        },
        error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    } else if (materialRequestId && this.mrService) {
      this.mrService.get(materialRequestId).subscribe({
        next: (mr: any) => {
          const mrItems = (mr.items ?? []).filter((it: any) => !itemIdParam || it.itemId === itemIdParam);
          if (mrItems.length > 0) {
            this.form.items = mrItems.map((it: any) => ({
              itemId: it.itemId ?? '',
              itemName: it.itemName ?? '',
              uom: it.uom ?? '',
              qty: Math.max(0, (it.quantity ?? 1) - (it.orderedQuantity ?? 0)) || it.quantity || 1,
              rate: it.rate ?? 0,
            }));
          }
          if (mr.requestNumber && !this.form.notes) {
            this.form.notes = `From Material Request ${mr.requestNumber}`;
          }
        },
        error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    } else if (itemIdParam && this.form.items.length === 1 && !this.form.items[0].itemId) {
      this.form.items[0] = { itemId: itemIdParam, itemName: '', uom: '', qty: 1, rate: 0 };
    }
  }

  addItem() { this.form.items.push({ itemId: '', itemName: '', uom: '', qty: 1, rate: 0 }); this.isDirty = true; }

  save() {
    this.saving = true;
    const itemLookup = new Map(this.availableItems().map(i => [i.id, i.itemName]));
    const dto = {
      companyId: this.companyContext.currentCompanyId(),
      supplierId: this.form.supplierId || undefined,
      transactionDate: this.form.transactionDate,
      validTill: this.form.validTill || undefined,
      currency: this.form.currency || this.companyContext.currentCurrency?.() || 'MYR',
      exchangeRate: this.form.exchangeRate && this.form.exchangeRate > 0 ? this.form.exchangeRate : 1,
      requestForQuotationId: this.form.requestForQuotationId || undefined,
      notes: this.form.notes || undefined,
      items: this.form.items
        .filter((i: any) => i.itemId)
        .map((i: any) => ({
          itemId: i.itemId,
          itemName: i.itemName || itemLookup.get(i.itemId) || undefined,
          uom: i.uom || undefined,
          qty: i.qty || 0,
          rate: i.rate || 0,
        }))
    };
    this.sqService.create(dto).subscribe({
      next: () => { this.isDirty = false; this.router.navigate(['/purchasing/supplier-quotations']); },
      error: (err) => {
        this.saving = false;
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveSupplierQuotation'));
      }
    });
  }

  hasUnsavedChanges(): boolean { return this.isDirty && !this.saving; }
}
