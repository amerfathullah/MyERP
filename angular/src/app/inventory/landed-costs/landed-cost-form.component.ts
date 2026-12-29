import { Component, inject, OnInit, signal, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { LandedCostVoucherService } from '../../proxy/inventory';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import { ProjectService } from '../../proxy/projects/project.service';
import { CurrencyExchangeService } from '../../proxy/accounting/currency-exchange.service';
import type { CreateLandedCostVoucherDto, LandedCostVoucherDto } from '../../proxy/dtos/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import { AccountSubType } from '../../proxy/accounting/account-sub-type.enum';

@Component({
  selector: 'app-lcv-form', standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="(voucherId ? '::EditLandedCostVoucher' : '::NewLandedCostVoucher') | abpLocalization">
      <div class="card"><div class="card-body">
        <div class="row mb-3">
          <div class="col-md-4">
            <label class="form-label">{{ '::PostingDate' | abpLocalization }}</label>
            <input type="date" class="form-control" (ngModelChange)="isDirty=true" [(ngModel)]="form.postingDate" />
          </div>
          <div class="col-md-4">
            <label class="form-label">{{ '::DistributionMethod' | abpLocalization }}</label>
            <select class="form-select" (ngModelChange)="isDirty=true" [(ngModel)]="form.distributionMethod">
              <option [ngValue]="0">{{ '::ByQuantity' | abpLocalization }}</option>
              <option [ngValue]="1">{{ '::ByAmount' | abpLocalization }}</option>
              <option [ngValue]="2">{{ '::Manual' | abpLocalization }}</option>
            </select>
          </div>
          <div class="col-md-4">
            <label class="form-label">{{ '::Notes' | abpLocalization }}</label>
            <input class="form-control" (ngModelChange)="isDirty=true" [(ngModel)]="form.notes" />
          </div>
        </div>

        <h6 class="mb-2">{{ '::ReceiptItems' | abpLocalization }}</h6>
        <div class="row mb-2 align-items-end">
          <div class="col-md-3">
            <label class="form-label">{{ '::ReceiptType' | abpLocalization }}</label>
            <select class="form-select form-select-sm" [(ngModel)]="loadReceiptType" (ngModelChange)="onReceiptTypeChanged()" [ngModelOptions]="{standalone: true}">
              <option value="PurchaseReceipt">{{ '::PurchaseReceipt' | abpLocalization }}</option>
              <option value="PurchaseInvoice">{{ '::PurchaseInvoice' | abpLocalization }}</option>
              <option value="StockEntry">{{ '::StockEntry' | abpLocalization }}</option>
              <option value="SubcontractingReceipt">{{ '::SubcontractingReceipt' | abpLocalization }}</option>
            </select>
          </div>
          <div class="col-md-6">
            <label class="form-label">{{ '::SubmittedReceipt' | abpLocalization }}</label>
            <select class="form-select form-select-sm" [(ngModel)]="loadReceiptId" [ngModelOptions]="{standalone: true}">
              <option value="">-- {{ '::Select' | abpLocalization }} --</option>
              @for (r of filteredReceipts(); track r.id) {
                <option [value]="r.id">{{ r.number }}</option>
              }
            </select>
          </div>
          <div class="col-md-3">
            <button class="btn btn-sm btn-outline-primary" [disabled]="!loadReceiptId" (click)="loadItemsFromReceipt()">
              <i class="fa fa-download me-1"></i>{{ '::LoadItems' | abpLocalization }}
            </button>
          </div>
        </div>
        <table class="table table-sm">
          <thead><tr><th>{{ '::ReceiptNumber' | abpLocalization }}</th><th>{{ '::Item' | abpLocalization }}</th><th>{{ '::Warehouse' | abpLocalization }}</th><th>{{ '::Quantity' | abpLocalization }}</th><th>{{ '::Amount' | abpLocalization }}</th><th>{{ '::ApplicableCharges' | abpLocalization }}</th><th></th></tr></thead>
          <tbody>
            @for (item of form.items; track $index) {
              <tr>
                <td>{{ item.receiptNumber || '—' }}<div class="small text-muted">{{ '::' + item.receiptType | abpLocalization }}</div></td>
                <td>{{ itemLabel(item) }}</td>
                <td>{{ item.warehouseName || '—' }}</td>
                <td><input type="number" class="form-control form-control-sm" min="0" (ngModelChange)="isDirty=true" [(ngModel)]="item.quantity" /></td>
                <td><input type="number" class="form-control form-control-sm" min="0" step="0.01" (ngModelChange)="isDirty=true" [(ngModel)]="item.amount" /></td>
                <td class="font-monospace text-end align-middle">
                  @if (form.distributionMethod === 2) {
                    <input type="number" class="form-control form-control-sm text-end" min="0" step="0.01" (ngModelChange)="isDirty=true" [(ngModel)]="item.applicableCharges" />
                  } @else {
                    {{ (item.applicableCharges ?? 0) | number:'1.2-2' }}
                  }
                </td>
                <td><button class="btn btn-sm btn-outline-danger" (click)="form.items.splice($index,1); isDirty=true"><i class="fa fa-trash"></i></button></td>
              </tr>
            }
            @empty {
              <tr><td colspan="7" class="text-muted">{{ '::NoItemsLoaded' | abpLocalization }}</td></tr>
            }
          </tbody>
        </table>

        <h6 class="mb-2">{{ '::Charges' | abpLocalization }}</h6>
        <table class="table table-sm">
          <thead><tr><th>{{ '::Account' | abpLocalization }}</th><th>{{ '::Description' | abpLocalization }}</th><th>{{ '::Amount' | abpLocalization }}</th><th>{{ '::ExchangeRate' | abpLocalization }}</th><th>{{ '::CostCenter' | abpLocalization }}</th><th>{{ '::Project' | abpLocalization }}</th><th></th></tr></thead>
          <tbody>
            @for (ch of form.charges; track $index) {
              <tr>
                <td>
                  <select class="form-select form-select-sm" [(ngModel)]="ch.expenseAccountId" (ngModelChange)="onChargeAccountChanged(ch)">
                    <option value="">-- {{ '::SelectAccount' | abpLocalization }} --</option>
                    @for (a of accounts(); track a.id) {
                      <option [value]="a.id">{{ a.accountCode }} — {{ a.accountName }}</option>
                    }
                  </select>
                </td>
                <td><input class="form-control form-control-sm" (ngModelChange)="isDirty=true" [(ngModel)]="ch.description" /></td>
                <td><input type="number" class="form-control form-control-sm" min="0" step="0.01" (ngModelChange)="isDirty=true" [(ngModel)]="ch.amount" /></td>
                <td>
                  @if (foreignCurrency(ch); as currency) {
                    <div class="input-group input-group-sm">
                      <span class="input-group-text">{{ currency }}</span>
                      <input type="number" class="form-control" min="0" step="any" (ngModelChange)="isDirty=true" [(ngModel)]="ch.exchangeRate" />
                    </div>
                    <div class="small text-muted text-end">{{ baseAmount(ch) | number:'1.2-2' }} {{ companyContext.currentCurrency() }}</div>
                  } @else { — }
                </td>
                <td>
                  <select class="form-select form-select-sm" (ngModelChange)="isDirty=true" [(ngModel)]="ch.costCenterId">
                    <option [ngValue]="null">--</option>
                    @for (cc of costCenters(); track cc.id) {
                      <option [value]="cc.id">{{ cc.name }}</option>
                    }
                  </select>
                </td>
                <td>
                  <select class="form-select form-select-sm" (ngModelChange)="isDirty=true" [(ngModel)]="ch.projectId">
                    <option [ngValue]="null">--</option>
                    @for (p of projects(); track p.id) {
                      <option [value]="p.id">{{ p.projectName }}</option>
                    }
                  </select>
                </td>
                <td><button class="btn btn-sm btn-outline-danger" (click)="form.charges.splice($index,1); isDirty=true"><i class="fa fa-trash"></i></button></td>
              </tr>
            }
          </tbody>
        </table>
        <button class="btn btn-sm btn-outline-primary mb-3" (click)="addCharge()"><i class="fa fa-plus me-1"></i>{{ '::AddCharge' | abpLocalization }}</button>

        <div class="d-flex justify-content-between align-items-center">
          <div class="d-flex gap-3 align-items-center">
            <span class="fw-bold">{{ '::TotalCharges' | abpLocalization }}: {{ getTotalCharges() | number:'1.2-2' }}</span>
            @if (form.distributionMethod === 2) {
              <span class="fw-bold" [class.text-danger]="Math.abs(getTotalDistributed() - getTotalCharges()) > 0.02" [class.text-success]="Math.abs(getTotalDistributed() - getTotalCharges()) <= 0.02">
                {{ '::TotalDistributed' | abpLocalization }}: {{ getTotalDistributed() | number:'1.2-2' }}
              </span>
            }
          </div>
          <div class="d-flex gap-2">
            <button type="button" class="btn btn-outline-info" (click)="previewDistribution()" [disabled]="calculatingDistribution() || form.items.length === 0 || getTotalCharges() <= 0">
              @if (calculatingDistribution()) { <span class="spinner-border spinner-border-sm me-1"></span> }
              <i class="fa fa-calculator me-1"></i>{{ '::PreviewDistribution' | abpLocalization }}
            </button>
            <a class="btn btn-secondary" [routerLink]="voucherId ? ['/inventory/landed-costs', voucherId] : ['/inventory/landed-costs']">{{ '::Cancel' | abpLocalization }}</a>
            <button class="btn btn-primary" (click)="save()" [disabled]="saving"><i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}</button>
          </div>
        </div>
      </div></div>
    </abp-page>
  `,
})
export class LandedCostFormComponent implements OnInit {
  private route = inject(ActivatedRoute, { optional: true });
  private landedCostVoucherService = inject(LandedCostVoucherService);
  private router = inject(Router);
  readonly companyContext = inject(CompanyContextService);
  private itemService = inject(ItemService);
  private accountService = inject(AccountService);
  private costCenterService = inject(CostCenterService);
  private projectService = inject(ProjectService);
  private currencyExchangeService = inject(CurrencyExchangeService);
  private toaster = inject(ToasterService);
  private l = inject(LocalizationService);

  readonly Math = Math;
  voucherId = '';
  saving = false;
  isDirty = false;
  calculatingDistribution = signal(false);
  selectedReceiptType = signal('PurchaseReceipt');
  get loadReceiptType(): string { return this.selectedReceiptType(); }
  set loadReceiptType(value: string) { this.selectedReceiptType.set(value); }
  loadReceiptId = '';
  availableItems = signal<{ id: string; itemCode: string; itemName: string }[]>([]);
  accounts = signal<{ id: string; accountCode: string; accountName: string; currency?: string | null }[]>([]);
  receipts = signal<{ id: string; number: string }[]>([]);
  invoices = signal<{ id: string; number: string }[]>([]);
  stockEntries = signal<{ id: string; number: string }[]>([]);
  subcontractingReceipts = signal<{ id: string; number: string }[]>([]);
  costCenters = signal<{ id: string; name: string }[]>([]);
  projects = signal<{ id: string; projectName: string }[]>([]);

  filteredReceipts = computed(() => {
    const type = this.selectedReceiptType();
    if (type === 'PurchaseInvoice') return this.invoices();
    if (type === 'StockEntry') return this.stockEntries();
    if (type === 'SubcontractingReceipt') return this.subcontractingReceipts();
    return this.receipts();
  });

  form: any = {
    postingDate: todayLocalDate(), distributionMethod: 1, notes: '',
    items: [] as any[],
    charges: [{ expenseAccountId: '', description: '', amount: 0, costCenterId: null, projectId: null }]
  };

  ngOnInit(): void {
    this.companyContext.load?.();
    const cid = this.companyContext.currentCompanyId() || '';
    this.itemService.getList({ companyId: cid || undefined, maxResultCount: 500 } as any).subscribe(r =>
      this.availableItems.set((r.items ?? []).map((i: any) => ({ id: i.id, itemCode: i.itemCode, itemName: i.itemName })))
    );
    this.accountService.getList({ companyId: cid || undefined, maxResultCount: 500, skipCount: 0, sorting: '' } as any).subscribe(r =>
      this.accounts.set(
        (r.items ?? [])
          .filter((a: any) =>
            !a.isGroup
            && a.accountSubType !== AccountSubType.Stock
            && a.accountSubType !== AccountSubType.AccountsReceivable
            && a.accountSubType !== AccountSubType.AccountsPayable
            && (!cid || !a.companyId || a.companyId === cid))
          .map((a: any) => ({ id: a.id, accountCode: a.accountCode, accountName: a.accountName, currency: a.currency }))
      )
    );
    this.loadEligibleReceipts('PurchaseReceipt');
    this.loadEligibleReceipts('PurchaseInvoice');
    this.loadEligibleReceipts('StockEntry');
    this.loadEligibleReceipts('SubcontractingReceipt');
    this.costCenterService.getList({ companyId: cid || undefined, maxResultCount: 500, skipCount: 0, sorting: '' } as any).subscribe({
      next: (r) => this.costCenters.set(
        (r.items ?? [])
          .filter((cc: any) => !cc.isGroup && (!cid || !cc.companyId || cc.companyId === cid))
          .map((cc: any) => ({ id: cc.id, name: cc.name }))
      ),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
    this.projectService.getList({ companyId: cid || undefined, maxResultCount: 500, skipCount: 0, sorting: '' } as any).subscribe({
      next: (r) => this.projects.set(
        (r.items ?? [])
          .filter((p: any) => !cid || !p.companyId || p.companyId === cid)
          .map((p: any) => ({ id: p.id, projectName: p.projectName }))
      ),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });

    this.voucherId = this.route?.snapshot?.paramMap?.get('id') ?? '';
    if (this.voucherId) {
      this.landedCostVoucherService.get(this.voucherId).subscribe({
        next: (voucher) => this.fillFrom(voucher),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
      return;
    }

    const qp = this.route?.snapshot?.queryParams ?? {};
    const qPiId = this.route?.snapshot?.queryParamMap?.get('purchaseInvoiceId') ?? qp['purchaseInvoiceId'];
    const qPrId = this.route?.snapshot?.queryParamMap?.get('purchaseReceiptId') ?? qp['purchaseReceiptId'];
    const qSeId = this.route?.snapshot?.queryParamMap?.get('stockEntryId') ?? qp['stockEntryId'];
    const qScrId = this.route?.snapshot?.queryParamMap?.get('subcontractingReceiptId') ?? qp['subcontractingReceiptId'];
    if (qPiId) {
      this.loadReceiptType = 'PurchaseInvoice';
      this.loadReceiptId = qPiId;
      this.loadItemsFromReceipt();
    } else if (qPrId) {
      this.loadReceiptType = 'PurchaseReceipt';
      this.loadReceiptId = qPrId;
      this.loadItemsFromReceipt();
    } else if (qSeId) {
      this.loadReceiptType = 'StockEntry';
      this.loadReceiptId = qSeId;
      this.loadItemsFromReceipt();
    } else if (qScrId) {
      this.loadReceiptType = 'SubcontractingReceipt';
      this.loadReceiptId = qScrId;
      this.loadItemsFromReceipt();
    }
  }

  private fillFrom(voucher: LandedCostVoucherDto): void {
    if (voucher.status !== 0) {
      // Only drafts can change; a submitted voucher is already on the books.
      this.router.navigate(['/inventory/landed-costs', this.voucherId]);
      return;
    }
    this.form = {
      postingDate: (voucher.postingDate ?? '').slice(0, 10),
      distributionMethod: voucher.distributionMethod ?? 1,
      notes: voucher.notes ?? '',
      items: (voucher.items ?? []).map(i => ({ ...i })),
      charges: (voucher.charges ?? []).map(c => ({
        expenseAccountId: c.expenseAccountId, description: c.description ?? '', amount: c.amount ?? 0,
        currencyCode: c.currencyCode, exchangeRate: c.currencyCode ? c.exchangeRate : null,
        costCenterId: c.costCenterId ?? null, projectId: c.projectId ?? null,
      })),
    };
  }

  /** Currency of the charge's account when it differs from the company's; charges are entered in it. */
  foreignCurrency(charge: any): string | null {
    const account = this.accounts().find(a => a.id === charge.expenseAccountId);
    const currency = account ? account.currency : charge.currencyCode;
    return currency && currency !== this.companyContext.currentCurrency() ? currency : null;
  }

  baseAmount(charge: any): number {
    const rate = this.foreignCurrency(charge) ? charge.exchangeRate || 0 : 1;
    return Math.round((charge.amount || 0) * rate * 100) / 100;
  }

  onChargeAccountChanged(charge: any): void {
    this.isDirty = true;
    charge.exchangeRate = null;
    const currency = this.foreignCurrency(charge);
    if (!currency) return;
    const accountId = charge.expenseAccountId;
    this.currencyExchangeService.getRate(currency, this.companyContext.currentCurrency(), this.form.postingDate).subscribe({
      next: (result) => {
        // A rate typed meanwhile, or another account picked, wins over this answer.
        if (charge.expenseAccountId === accountId && !charge.exchangeRate) charge.exchangeRate = result.rate || null;
      },
      error: () => this.toaster.warn('::EnterExchangeRate'),
    });
  }

  onReceiptTypeChanged(): void {
    this.loadReceiptId = '';
  }

  private loadEligibleReceipts(receiptType: string): void {
    const companyId = this.companyContext.currentCompanyId();
    if (!companyId || !this.landedCostVoucherService.getEligibleReceipts) return;
    this.landedCostVoucherService.getEligibleReceipts({ companyId, receiptType }).subscribe({
      next: (rows) => {
        const mapped = (rows ?? []).map(r => ({
          id: r.id ?? '',
          number: r.documentNumber ?? r.id ?? '',
        }));
        if (receiptType === 'PurchaseInvoice') {
          this.invoices.set(mapped);
        } else if (receiptType === 'StockEntry') {
          this.stockEntries.set(mapped);
        } else if (receiptType === 'SubcontractingReceipt') {
          this.subcontractingReceipts.set(mapped);
        } else {
          this.receipts.set(mapped);
        }
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  itemLabel(row: any): string {
    const i = row.itemCode ? row : this.availableItems().find(x => x.id === row.itemId);
    return i ? `${i.itemCode} — ${i.itemName}` : row.itemId;
  }

  loadItemsFromReceipt() {
    if (!this.loadReceiptId) return;
    const companyId = this.companyContext.currentCompanyId();
    this.landedCostVoucherService.getReceiptItems({
      companyId, receiptType: this.loadReceiptType, receiptIds: [this.loadReceiptId]
    }).subscribe({
      next: (items) => {
        const listed = new Set(this.form.items.map((i: any) => i.receiptItemId).filter(Boolean));
        for (const it of items ?? []) {
          if (it.receiptItemId && listed.has(it.receiptItemId)) continue;
          this.form.items.push({
            receiptItemId: it.receiptItemId, receiptNumber: it.receiptNumber, warehouseName: it.warehouseName,
            itemCode: it.itemCode, itemName: it.itemName, description: it.description,
            receiptId: it.receiptId, receiptType: it.receiptType, itemId: it.itemId,
            quantity: it.quantity || 0, amount: it.amount || 0,
          });
        }
        this.isDirty = true;
        this.loadReceiptId = '';
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  addCharge() { this.form.charges.push({ expenseAccountId: '', description: '', amount: 0, costCenterId: null, projectId: null }); this.isDirty = true; }
  getTotalCharges(): number { return this.form.charges.reduce((s: number, c: any) => s + this.baseAmount(c), 0); }
  getTotalDistributed(): number { return this.form.items.reduce((s: number, i: any) => s + (i.applicableCharges || 0), 0); }

  previewDistribution(): void {
    const totalCharges = this.getTotalCharges();
    if (this.form.items.length === 0 || totalCharges <= 0 || this.calculatingDistribution()) return;

    this.calculatingDistribution.set(true);
    this.landedCostVoucherService.calculateDistribution({
      distributionMethod: this.form.distributionMethod,
      totalCharges,
      charges: this.form.charges
        .filter((c: any) => c.expenseAccountId && c.amount > 0)
        .map((c: any) => ({
          expenseAccountId: c.expenseAccountId,
          description: c.description || '',
          amount: this.baseAmount(c),
          costCenterId: c.costCenterId || null,
          projectId: c.projectId || null,
        })),
      items: this.form.items.map((i: any) => ({
        receiptId: i.receiptId,
        receiptType: i.receiptType,
        itemId: i.itemId,
        quantity: i.quantity || 0,
        amount: i.amount || 0,
        applicableCharges: i.applicableCharges || 0,
      })),
    }).subscribe({
      next: res => {
        this.calculatingDistribution.set(false);
        const distributed = res.distributedItems ?? [];
        this.form.items = this.form.items.map((item: any, idx: number) => ({
          ...item,
          applicableCharges: distributed[idx]?.applicableCharges ?? item.applicableCharges ?? 0,
        }));
      },
      error: (err: any) => {
        this.calculatingDistribution.set(false);
        this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::OperationFailed')));
      },
    });
  }

  save() {
    if (this.form.charges.some((c: any) => c.amount > 0 && this.foreignCurrency(c) && !(c.exchangeRate > 0))) {
      this.toaster.error('::EnterExchangeRate');
      return;
    }

    this.saving = true;
    const dto: CreateLandedCostVoucherDto = {
      companyId: this.companyContext.currentCompanyId(),
      postingDate: this.form.postingDate,
      distributionMethod: this.form.distributionMethod,
      notes: this.form.notes || null,
      items: this.form.items
        .filter((i: any) => i.itemId && i.receiptId)
        .map((i: any) => ({
          receiptId: i.receiptId,
          receiptType: i.receiptType,
          receiptItemId: i.receiptItemId ?? null,
          itemId: i.itemId,
          description: i.description ?? null,
          quantity: i.quantity || 0,
          amount: i.amount || 0,
          applicableCharges: i.applicableCharges || 0,
        })),
      charges: this.form.charges
        .filter((c: any) => c.expenseAccountId && c.amount > 0)
        .map((c: any) => ({
          expenseAccountId: c.expenseAccountId, description: c.description || '', amount: c.amount,
          exchangeRate: this.foreignCurrency(c) ? c.exchangeRate : null,
          costCenterId: c.costCenterId || null, projectId: c.projectId || null,
        }))
    };
    const request = this.voucherId
      ? this.landedCostVoucherService.update(this.voucherId, dto)
      : this.landedCostVoucherService.create(dto);
    request.subscribe({
      next: (saved) => { this.isDirty = false; this.router.navigate(['/inventory/landed-costs', saved.id]); },
      error: (err: any) => {
        this.saving = false;
        this.toaster.error(extractAbpErrorMessage(err, '::SaveFailed'));
      }
    });
  }

  hasUnsavedChanges(): boolean { return this.isDirty && !this.saving; }
}