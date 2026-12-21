import { Component, inject, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { RequestForQuotationService } from '../../proxy/purchasing/request-for-quotation.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
@Component({
  selector: 'app-rfq-form',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::NewRFQ' | abpLocalization">
      <div class="card"><div class="card-body">
        <div class="row mb-3">
          <div class="col-md-6">
            <label class="form-label">{{ '::Date' | abpLocalization }}</label>
            <input type="date" class="form-control" [(ngModel)]="form.transactionDate" (ngModelChange)="isDirty=true" />
          </div>
          <div class="col-md-6">
            <label class="form-label">{{ '::Currency' | abpLocalization }}</label>
            <input class="form-control" [(ngModel)]="form.currencyCode" (ngModelChange)="isDirty=true" />
          </div>
        </div>
        <div class="mb-3">
          <label class="form-label">{{ '::MessageForSupplier' | abpLocalization }}</label>
          <textarea class="form-control" rows="3" [(ngModel)]="form.messageForSupplier" (ngModelChange)="isDirty=true"></textarea>
        </div>

        <h6>{{ '::Items' | abpLocalization }}</h6>
        <table class="table table-sm mb-3">
          <thead><tr><th>{{ '::Item' | abpLocalization }}</th><th>{{ '::Qty' | abpLocalization }}</th><th>{{ '::UOM' | abpLocalization }}</th><th></th></tr></thead>
          <tbody>
            @for (item of form.items; track $index) {
              <tr>
                <td><input class="form-control form-control-sm" [(ngModel)]="item.description" /></td>
                <td><input type="number" class="form-control form-control-sm" [(ngModel)]="item.qty" /></td>
                <td><input class="form-control form-control-sm" [(ngModel)]="item.uom" /></td>
                <td><button class="btn btn-sm btn-outline-danger" (click)="form.items.splice($index, 1)"><i class="fa fa-trash"></i></button></td>
              </tr>
            }
          </tbody>
        </table>
        <button class="btn btn-sm btn-outline-primary mb-3" (click)="form.items.push({itemId:'',description:'',qty:1,uom:'Unit'})">
          <i class="fa fa-plus me-1"></i>{{ '::AddItem' | abpLocalization }}
        </button>

        <h6>{{ '::Suppliers' | abpLocalization }}</h6>
        <table class="table table-sm mb-3">
          <thead><tr><th>{{ '::Supplier' | abpLocalization }}</th><th>{{ '::Email' | abpLocalization }}</th><th></th></tr></thead>
          <tbody>
            @for (s of form.suppliers; track $index) {
              <tr>
                <td><input class="form-control form-control-sm" [(ngModel)]="s.supplierName" /></td>
                <td><input class="form-control form-control-sm" [(ngModel)]="s.email" /></td>
                <td><button class="btn btn-sm btn-outline-danger" (click)="form.suppliers.splice($index, 1)"><i class="fa fa-trash"></i></button></td>
              </tr>
            }
          </tbody>
        </table>
        <button class="btn btn-sm btn-outline-primary mb-3" (click)="form.suppliers.push({supplierId:'',email:''})">
          <i class="fa fa-plus me-1"></i>{{ '::AddSupplier' | abpLocalization }}
        </button>

        <div class="d-flex justify-content-end gap-2">
          <button class="btn btn-secondary" routerLink="/purchasing/rfq">{{ '::Cancel' | abpLocalization }}</button>
          <button class="btn btn-primary" (click)="save()" [disabled]="saving">
            <i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}
          </button>
        </div>
      </div></div>
    </abp-page>
  `,
})
export class RfqFormComponent {
  private service = inject(RequestForQuotationService);
  private router = inject(Router);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);
  saving = false;
  isDirty = false;
  form: any = {
    transactionDate: todayLocalDate(),
    currencyCode: this.companyContext.currentCurrency?.() || 'MYR',
    messageForSupplier: '',
    items: [{ itemId: '', description: '', qty: 1, uom: 'Unit' }],
    suppliers: [{ supplierId: '', email: '' }],
  };

  save() {
    this.saving = true;
    const payload = {
      ...this.form,
      companyId: this.companyContext.currentCompanyId() ?? undefined,
    };
    this.service.create(payload).subscribe({
      next: () => { this.isDirty = false; this.router.navigate(['/purchasing/rfq']); },
      error: (err) => {
        this.saving = false;
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveRfq'));
      },
    });
  }

  hasUnsavedChanges(): boolean { return this.isDirty && !this.saving; }
}
