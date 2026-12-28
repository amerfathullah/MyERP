import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { PromotionalSchemeService } from '../../proxy/sales/promotional-scheme.service';
import { pricingRuleApplyOnOptions, PricingRuleApplyOn } from '../../proxy/sales/pricing-rule-apply-on.enum';
import { pricingRuleTypeOptions, PricingRuleType } from '../../proxy/sales/pricing-rule-type.enum';
import { promotionalSchemeApplicableForOptions, PromotionalSchemeApplicableFor } from '../../proxy/sales/promotional-scheme-applicable-for.enum';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { ItemGroupService } from '../../proxy/inventory/item-group.service';
import { BrandService } from '../../proxy/inventory/brand.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import type { PricingRuleDto } from '../../proxy/sales/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-promotional-scheme-form', standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="(isEdit() ? '::EditPromotionalScheme' : '::NewPromotionalScheme') | abpLocalization">
      <div class="card mb-3"><div class="card-body">
        <div class="row mb-3 g-3">
          <div class="col-md-4">
            <label class="form-label">{{ '::Title' | abpLocalization }} *</label>
            <input class="form-control" [(ngModel)]="form.title" />
          </div>
          <div class="col-md-2">
            <label class="form-label">{{ '::ApplyOn' | abpLocalization }}</label>
            <select class="form-select" [(ngModel)]="form.applyOn" (ngModelChange)="onApplyOnChange()">
              @for (o of applyOnOptions; track o.value) {
                <option [ngValue]="o.value">{{ o.key }}</option>
              }
            </select>
          </div>
          <div class="col-md-3">
            <label class="form-label">{{ '::ApplicableFor' | abpLocalization }}</label>
            <select class="form-select" [(ngModel)]="form.applicableFor" (ngModelChange)="onApplicableForChange()">
              @for (o of applicableForOptions; track o.value) {
                <option [ngValue]="o.value">{{ o.key }}</option>
              }
            </select>
          </div>
          <div class="col-md-3 d-flex align-items-end gap-3">
            <div class="form-check">
              <input type="checkbox" class="form-check-input" id="selling" [(ngModel)]="form.selling" />
              <label class="form-check-label" for="selling">{{ '::Selling' | abpLocalization }}</label>
            </div>
            <div class="form-check">
              <input type="checkbox" class="form-check-input" id="buying" [(ngModel)]="form.buying" />
              <label class="form-check-label" for="buying">{{ '::Buying' | abpLocalization }}</label>
            </div>
            <div class="form-check">
              <input type="checkbox" class="form-check-input" id="disabled" [(ngModel)]="form.isDisabled" />
              <label class="form-check-label" for="disabled">{{ '::IsDisabled' | abpLocalization }}</label>
            </div>
          </div>
        </div>

        <div class="row mb-3 g-3">
          <div class="col-md-3">
            <label class="form-label">{{ '::ValidFrom' | abpLocalization }}</label>
            <input type="date" class="form-control" [(ngModel)]="form.validFrom" />
          </div>
          <div class="col-md-3">
            <label class="form-label">{{ '::ValidUpto' | abpLocalization }}</label>
            <input type="date" class="form-control" [(ngModel)]="form.validUpto" />
          </div>
          <div class="col-md-6 d-flex align-items-end flex-wrap gap-3">
            <div class="form-check">
              <input type="checkbox" class="form-check-input" id="mixed" [(ngModel)]="form.mixedConditions" />
              <label class="form-check-label" for="mixed">{{ '::MixedConditions' | abpLocalization }}</label>
            </div>
            <div class="form-check">
              <input type="checkbox" class="form-check-input" id="cumulative" [(ngModel)]="form.isCumulative" />
              <label class="form-check-label" for="cumulative">{{ '::IsCumulative' | abpLocalization }}</label>
            </div>
            <div class="form-check">
              <input type="checkbox" class="form-check-input" id="otherItem" [(ngModel)]="form.applyRuleOnOtherItem" />
              <label class="form-check-label" for="otherItem">{{ '::ApplyRuleOnOtherItem' | abpLocalization }}</label>
            </div>
          </div>
        </div>

        @if (form.applyRuleOnOtherItem) {
          <div class="row mb-3 g-3 border rounded p-2 bg-light">
            <div class="col-md-3">
              <label class="form-label">{{ '::OtherApplyOn' | abpLocalization }} *</label>
              <select class="form-select form-select-sm" [(ngModel)]="form.otherApplyOn" (ngModelChange)="form.otherTargetId = null">
                @for (o of otherApplyOnOptions; track o.value) {
                  <option [ngValue]="o.value">{{ o.key }}</option>
                }
              </select>
            </div>
            <div class="col-md-5">
              <label class="form-label">{{ '::OtherTarget' | abpLocalization }} *</label>
              <select class="form-select form-select-sm" [(ngModel)]="form.otherTargetId">
                <option [ngValue]="null">--</option>
                @for (o of otherTargetOptions(); track o.id) {
                  <option [ngValue]="o.id">{{ o.name }}</option>
                }
              </select>
            </div>
          </div>
        }

        @if (form.applyOn !== applyOnTransaction) {
          <h6 class="mb-2">{{ '::Targets' | abpLocalization }} ({{ targetTypeLabel() | abpLocalization }})</h6>
          <div class="d-flex flex-wrap gap-2 mb-2">
            @for (t of form.targets; track $index) {
              <span class="badge bg-light text-dark border d-flex align-items-center gap-1">
                {{ t.targetName }}
                <i class="fa fa-times cursor-pointer" (click)="form.targets.splice($index,1)"></i>
              </span>
            }
          </div>
          <select class="form-select form-select-sm mb-3" style="max-width:400px" (change)="addTarget($any($event.target).value); $any($event.target).value=''">
            <option value="">-- {{ '::AddTarget' | abpLocalization }} --</option>
            @for (i of targetOptions(); track i.id) {
              <option [value]="i.id">{{ i.name }}</option>
            }
          </select>
        }

        @if (form.applicableFor !== applicableForNone) {
          <h6 class="mb-2">{{ '::Parties' | abpLocalization }}</h6>
          <div class="d-flex flex-wrap gap-2 mb-2">
            @for (p of form.parties; track $index) {
              <span class="badge bg-light text-dark border d-flex align-items-center gap-1">
                {{ p.partyName }}
                <i class="fa fa-times cursor-pointer" (click)="form.parties.splice($index,1)"></i>
              </span>
            }
          </div>
          <select class="form-select form-select-sm mb-3" style="max-width:400px" (change)="addParty($any($event.target).value); $any($event.target).value=''">
            <option value="">-- {{ '::AddParty' | abpLocalization }} --</option>
            @for (p of partyOptions(); track p.id) {
              <option [value]="p.id">{{ p.name }}</option>
            }
          </select>
        }

        <h6 class="mb-2">{{ '::PriceDiscountSlabs' | abpLocalization }}</h6>
        <div class="table-responsive">
          <table class="table table-sm align-middle">
            <thead><tr>
              <th>{{ '::Type' | abpLocalization }}</th>
              <th>{{ '::DiscountPercentage' | abpLocalization }}</th>
              <th>{{ '::DiscountAmount' | abpLocalization }}</th>
              <th>{{ '::Rate' | abpLocalization }}</th>
              <th>{{ '::MinQty' | abpLocalization }}</th>
              <th>{{ '::MaxQty' | abpLocalization }}</th>
              <th>{{ '::MinAmount' | abpLocalization }}</th>
              <th>{{ '::MaxAmount' | abpLocalization }}</th>
              <th>{{ '::Warehouse' | abpLocalization }}</th>
              <th>{{ '::Priority' | abpLocalization }}</th>
              <th>{{ '::Description' | abpLocalization }}</th>
              <th class="text-center">{{ '::Disabled' | abpLocalization }}</th>
              <th></th>
            </tr></thead>
            <tbody>
              @for (s of form.priceDiscountSlabs; track $index) {
                <tr>
                  <td>
                    <select class="form-select form-select-sm" style="min-width:110px" [(ngModel)]="s.rateOrDiscount">
                      @for (o of rateOrDiscountOptions; track o.value) { <option [ngValue]="o.value">{{ o.key }}</option> }
                    </select>
                  </td>
                  <td><input type="number" min="0" max="100" step="0.01" class="form-control form-control-sm" [(ngModel)]="s.discountPercentage" /></td>
                  <td><input type="number" min="0" step="0.01" class="form-control form-control-sm" [(ngModel)]="s.discountAmount" /></td>
                  <td><input type="number" min="0" step="0.01" class="form-control form-control-sm" [(ngModel)]="s.rate" /></td>
                  <td><input type="number" min="0" class="form-control form-control-sm" [(ngModel)]="s.minQty" /></td>
                  <td><input type="number" min="0" class="form-control form-control-sm" [(ngModel)]="s.maxQty" /></td>
                  <td><input type="number" min="0" step="0.01" class="form-control form-control-sm" [(ngModel)]="s.minAmount" /></td>
                  <td><input type="number" min="0" step="0.01" class="form-control form-control-sm" [(ngModel)]="s.maxAmount" /></td>
                  <td>
                    <select class="form-select form-select-sm" style="min-width:130px" [(ngModel)]="s.warehouseId">
                      <option [ngValue]="null">—</option>
                      @for (w of warehouses(); track w.id) { <option [ngValue]="w.id">{{ w.name }}</option> }
                    </select>
                  </td>
                  <td><input type="number" min="0" class="form-control form-control-sm" style="width:70px" [(ngModel)]="s.priority" /></td>
                  <td><input class="form-control form-control-sm" style="min-width:130px" [(ngModel)]="s.description" /></td>
                  <td class="text-center"><input type="checkbox" class="form-check-input" [(ngModel)]="s.isDisabled" /></td>
                  <td><button class="btn btn-sm btn-outline-danger" (click)="form.priceDiscountSlabs.splice($index,1)"><i class="fa fa-trash"></i></button></td>
                </tr>
              }
            </tbody>
          </table>
        </div>
        <button class="btn btn-sm btn-outline-primary mb-3" (click)="addPriceSlab()"><i class="fa fa-plus me-1"></i>{{ '::AddItem' | abpLocalization }}</button>

        <h6 class="mb-2">{{ '::ProductDiscountSlabs' | abpLocalization }}</h6>
        <div class="table-responsive">
          <table class="table table-sm align-middle">
            <thead><tr>
              <th>{{ '::FreeItem' | abpLocalization }}</th>
              <th class="text-center">{{ '::SameItem' | abpLocalization }}</th>
              <th>{{ '::FreeQty' | abpLocalization }}</th>
              <th>{{ '::FreeItemRate' | abpLocalization }}</th>
              <th>{{ '::MinQty' | abpLocalization }}</th>
              <th>{{ '::MaxQty' | abpLocalization }}</th>
              <th>{{ '::MinAmount' | abpLocalization }}</th>
              <th>{{ '::MaxAmount' | abpLocalization }}</th>
              <th>{{ '::Warehouse' | abpLocalization }}</th>
              <th>{{ '::Priority' | abpLocalization }}</th>
              <th class="text-center">{{ '::IsRecursive' | abpLocalization }}</th>
              <th>{{ '::RecurseFor' | abpLocalization }}</th>
              <th class="text-center">{{ '::RoundFreeQty' | abpLocalization }}</th>
              <th class="text-center">{{ '::Disabled' | abpLocalization }}</th>
              <th></th>
            </tr></thead>
            <tbody>
              @for (s of form.productDiscountSlabs; track $index) {
                <tr>
                  <td>
                    @if (!s.sameItem) {
                      <select class="form-select form-select-sm" style="min-width:140px" [(ngModel)]="s.freeItemId">
                        <option value="">--</option>
                        @for (i of availableItems(); track i.id) { <option [value]="i.id">{{ i.itemCode }} — {{ i.itemName }}</option> }
                      </select>
                    } @else { <span class="text-muted small">{{ '::SameItem' | abpLocalization }}</span> }
                  </td>
                  <td class="text-center"><input type="checkbox" class="form-check-input" [(ngModel)]="s.sameItem" (ngModelChange)="s.sameItem ? (s.freeItemId = '') : null" /></td>
                  <td><input type="number" min="0.01" step="0.01" class="form-control form-control-sm" style="width:80px" [(ngModel)]="s.freeQty" /></td>
                  <td><input type="number" min="0" step="0.01" class="form-control form-control-sm" style="width:90px" [(ngModel)]="s.freeItemRate" /></td>
                  <td><input type="number" min="0" class="form-control form-control-sm" style="width:80px" [(ngModel)]="s.minQty" /></td>
                  <td><input type="number" min="0" class="form-control form-control-sm" style="width:80px" [(ngModel)]="s.maxQty" /></td>
                  <td><input type="number" min="0" step="0.01" class="form-control form-control-sm" style="width:90px" [(ngModel)]="s.minAmount" /></td>
                  <td><input type="number" min="0" step="0.01" class="form-control form-control-sm" style="width:90px" [(ngModel)]="s.maxAmount" /></td>
                  <td>
                    <select class="form-select form-select-sm" style="min-width:130px" [(ngModel)]="s.warehouseId">
                      <option [ngValue]="null">—</option>
                      @for (w of warehouses(); track w.id) { <option [ngValue]="w.id">{{ w.name }}</option> }
                    </select>
                  </td>
                  <td><input type="number" min="0" class="form-control form-control-sm" style="width:70px" [(ngModel)]="s.priority" /></td>
                  <td class="text-center"><input type="checkbox" class="form-check-input" [(ngModel)]="s.isRecursive" /></td>
                  <td><input type="number" min="0" class="form-control form-control-sm" style="width:80px" [(ngModel)]="s.recurseFor" [disabled]="!s.isRecursive" /></td>
                  <td class="text-center"><input type="checkbox" class="form-check-input" [(ngModel)]="s.roundFreeQty" /></td>
                  <td class="text-center"><input type="checkbox" class="form-check-input" [(ngModel)]="s.isDisabled" /></td>
                  <td><button class="btn btn-sm btn-outline-danger" (click)="form.productDiscountSlabs.splice($index,1)"><i class="fa fa-trash"></i></button></td>
                </tr>
              }
            </tbody>
          </table>
        </div>
        <button class="btn btn-sm btn-outline-primary mb-3" (click)="addProductSlab()"><i class="fa fa-plus me-1"></i>{{ '::AddItem' | abpLocalization }}</button>

        <div class="d-flex justify-content-end gap-2">
          <a class="btn btn-secondary" routerLink="/sales/promotional-schemes">{{ '::Cancel' | abpLocalization }}</a>
          <button class="btn btn-primary" (click)="save()" [disabled]="saving()"><i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}</button>
        </div>
      </div></div>

      @if (isEdit()) {
        <div class="card">
          <div class="card-header d-flex justify-content-between align-items-center">
            <h6 class="mb-0">
              <i class="fa fa-sitemap me-2"></i>{{ '::GeneratedPricingRules' | abpLocalization }}
              <span class="badge bg-primary ms-2">{{ generatedRules().length }}</span>
            </h6>
            <button class="btn btn-sm btn-outline-primary" (click)="regenerateRules()" [disabled]="regenerating()">
              @if (regenerating()) { <span class="spinner-border spinner-border-sm me-1"></span> }
              <i class="fa fa-sync me-1"></i>{{ '::RegeneratePricingRules' | abpLocalization }}
            </button>
          </div>
          <div class="card-body p-0">
            @if (generatedRules().length === 0) {
              <div class="text-center text-muted py-3 small">{{ '::NoGeneratedPricingRulesYet' | abpLocalization }}</div>
            } @else {
              <table class="table table-sm table-hover mb-0 align-middle">
                <thead>
                  <tr>
                    <th>{{ '::Title' | abpLocalization }}</th>
                    <th>{{ '::Type' | abpLocalization }}</th>
                    <th class="text-end">{{ '::DiscountPercentage' | abpLocalization }} / {{ '::Rate' | abpLocalization }}</th>
                    <th class="text-end">{{ '::MinQty' | abpLocalization }} - {{ '::MaxQty' | abpLocalization }}</th>
                    <th class="text-end">{{ '::Priority' | abpLocalization }}</th>
                    <th>{{ '::Status' | abpLocalization }}</th>
                  </tr>
                </thead>
                <tbody>
                  @for (rule of generatedRules(); track rule.id) {
                    <tr>
                      <td class="fw-semibold">{{ rule.title }}</td>
                      <td>{{ ruleTypeLabel(rule.ruleType) }}</td>
                      <td class="text-end font-monospace">{{ ruleValueSummary(rule) }}</td>
                      <td class="text-end font-monospace">{{ rule.minQty ?? 0 }} – {{ rule.maxQty ? rule.maxQty : '∞' }}</td>
                      <td class="text-end font-monospace">{{ rule.priority ?? 1 }}</td>
                      <td>
                        @if (rule.isDisabled) {
                          <span class="badge bg-secondary">{{ '::Disabled' | abpLocalization }}</span>
                        } @else {
                          <span class="badge bg-success">{{ '::Active' | abpLocalization }}</span>
                        }
                      </td>
                    </tr>
                  }
                </tbody>
              </table>
            }
          </div>
        </div>
      }
    </abp-page>
  `,
})
export class PromotionalSchemeFormComponent implements OnInit {
  private service = inject(PromotionalSchemeService);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);
  private itemService = inject(ItemService);
  private itemGroupService = inject(ItemGroupService);
  private brandService = inject(BrandService, { optional: true });
  private warehouseService = inject(WarehouseService, { optional: true });
  private customerService = inject(CustomerService);
  private supplierService = inject(SupplierService);

  applyOnOptions = pricingRuleApplyOnOptions;
  otherApplyOnOptions = pricingRuleApplyOnOptions.filter(o => o.value !== PricingRuleApplyOn.TransactionTotal);
  applicableForOptions = promotionalSchemeApplicableForOptions;
  rateOrDiscountOptions = pricingRuleTypeOptions.filter(o => o.value === PricingRuleType.Discount || o.value === PricingRuleType.Rate);
  applyOnTransaction = PricingRuleApplyOn.TransactionTotal;
  applyOnItemGroup = PricingRuleApplyOn.ItemGroup;
  applyOnBrand = PricingRuleApplyOn.Brand;
  applicableForNone = PromotionalSchemeApplicableFor.None;

  saving = signal(false);
  regenerating = signal(false);
  isEdit = signal(false);
  private schemeId: string | null = null;

  availableItems = signal<{ id: string; itemCode: string; itemName: string }[]>([]);
  itemGroups = signal<{ id: string; name: string }[]>([]);
  brands = signal<{ id: string; name: string }[]>([]);
  warehouses = signal<{ id: string; name: string }[]>([]);
  customers = signal<{ id: string; name: string }[]>([]);
  suppliers = signal<{ id: string; name: string }[]>([]);
  generatedRules = signal<PricingRuleDto[]>([]);

  form: any = {
    title: '', isDisabled: false, applyOn: PricingRuleApplyOn.ItemCode,
    mixedConditions: false, isCumulative: false, applyRuleOnOtherItem: false,
    otherApplyOn: PricingRuleApplyOn.ItemCode, otherTargetId: null,
    selling: true, buying: false, applicableFor: PromotionalSchemeApplicableFor.None,
    validFrom: null, validUpto: null,
    targets: [] as { targetId: string; targetName: string }[],
    parties: [] as { partyId: string; partyName: string }[],
    priceDiscountSlabs: [] as any[],
    productDiscountSlabs: [] as any[],
  };

  ngOnInit(): void {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.itemService.getList({ companyId, maxResultCount: 500 } as any).subscribe(r =>
      this.availableItems.set((r.items ?? []).map((i: any) => ({ id: i.id, itemCode: i.itemCode, itemName: i.itemName }))));
    this.itemGroupService.getList({ maxResultCount: 500 } as any).subscribe(r =>
      this.itemGroups.set((r.items ?? []).map((g: any) => ({ id: g.id, name: g.itemGroupName ?? g.name }))));
    this.brandService?.getList({ maxResultCount: 500 } as any).subscribe(r =>
      this.brands.set((r.items ?? []).map((b: any) => ({ id: b.id, name: b.brandName ?? b.name }))));
    this.warehouseService?.getList({ maxResultCount: 500 } as any).subscribe(r =>
      this.warehouses.set((r.items ?? []).map((w: any) => ({ id: w.id, name: w.warehouseName ?? w.name }))));
    this.customerService.getList({ maxResultCount: 500 } as any).subscribe(r =>
      this.customers.set((r.items ?? []).map((c: any) => ({ id: c.id, name: c.customerName ?? c.name }))));
    this.supplierService.getList({ maxResultCount: 500 } as any).subscribe(r =>
      this.suppliers.set((r.items ?? []).map((s: any) => ({ id: s.id, name: s.supplierName ?? s.name }))));

    const id = this.route.snapshot.paramMap.get('id');
    if (id) {
      this.isEdit.set(true);
      this.schemeId = id;
      this.service.get(id).subscribe({
        next: s => {
          this.form = {
            title: s.title, isDisabled: s.isDisabled, applyOn: s.applyOn,
            mixedConditions: s.mixedConditions, isCumulative: s.isCumulative,
            applyRuleOnOtherItem: s.applyRuleOnOtherItem,
            otherApplyOn: s.otherApplyOn ?? PricingRuleApplyOn.ItemCode,
            otherTargetId: s.otherTargetId ?? null,
            selling: s.selling, buying: s.buying, applicableFor: s.applicableFor,
            validFrom: s.validFrom ? s.validFrom.substring(0, 10) : null,
            validUpto: s.validUpto ? s.validUpto.substring(0, 10) : null,
            currencyId: s.currencyId,
            targets: (s.targets ?? []).map(t => ({ targetId: t.targetId, targetName: t.targetName })),
            parties: (s.parties ?? []).map(p => ({ partyId: p.partyId, partyName: p.partyName })),
            priceDiscountSlabs: (s.priceDiscountSlabs ?? []).map(sl => ({ ...sl })),
            productDiscountSlabs: (s.productDiscountSlabs ?? []).map(sl => ({ ...sl, freeItemId: sl.freeItemId ?? '' })),
          };
          this.loadGeneratedRules(id);
        },
        error: err => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
      });
    }
  }

  private loadGeneratedRules(id: string): void {
    this.service.getGeneratedPricingRules?.(id)?.subscribe({
      next: rules => this.generatedRules.set(rules ?? []),
      error: () => this.generatedRules.set([]),
    });
  }

  regenerateRules(): void {
    if (!this.schemeId) return;
    this.regenerating.set(true);
    this.service.regeneratePricingRules(this.schemeId).subscribe({
      next: () => {
        this.regenerating.set(false);
        this.toaster.success('::PricingRulesRegenerated');
        this.loadGeneratedRules(this.schemeId!);
      },
      error: err => {
        this.regenerating.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  onApplyOnChange(): void {
    this.form.targets = [];
  }

  onApplicableForChange(): void {
    this.form.parties = [];
  }

  targetTypeLabel(): string {
    if (this.form.applyOn === this.applyOnItemGroup) return '::ItemGroup';
    if (this.form.applyOn === this.applyOnBrand) return '::Brand';
    return '::Item';
  }

  targetOptions(): { id: string; name: string }[] {
    if (this.form.applyOn === this.applyOnItemGroup) {
      return this.itemGroups().filter(g => !this.form.targets.some((t: any) => t.targetId === g.id));
    }
    if (this.form.applyOn === this.applyOnBrand) {
      return this.brands().filter(b => !this.form.targets.some((t: any) => t.targetId === b.id));
    }
    return this.availableItems()
      .map(i => ({ id: i.id, name: `${i.itemCode} — ${i.itemName}` }))
      .filter(i => !this.form.targets.some((t: any) => t.targetId === i.id));
  }

  otherTargetOptions(): { id: string; name: string }[] {
    if (this.form.otherApplyOn === this.applyOnItemGroup) return this.itemGroups();
    if (this.form.otherApplyOn === this.applyOnBrand) return this.brands();
    return this.availableItems().map(i => ({ id: i.id, name: `${i.itemCode} — ${i.itemName}` }));
  }

  partyOptions(): { id: string; name: string }[] {
    const list = this.form.applicableFor === PromotionalSchemeApplicableFor.Supplier || this.form.applicableFor === PromotionalSchemeApplicableFor.SupplierGroup
      ? this.suppliers() : this.customers();
    return list.filter(p => !this.form.parties.some((x: any) => x.partyId === p.id));
  }

  addTarget(id: string): void {
    if (!id) return;
    const found = this.targetOptions().find((x: any) => x.id === id);
    this.form.targets.push({ targetId: id, targetName: found?.name ?? id });
  }

  addParty(id: string): void {
    if (!id) return;
    const found = this.partyOptions().find(p => p.id === id);
    this.form.parties.push({ partyId: id, partyName: found?.name ?? id });
  }

  addPriceSlab(): void {
    this.form.priceDiscountSlabs.push({
      rateOrDiscount: PricingRuleType.Discount, discountPercentage: 0, discountAmount: 0, rate: 0,
      minQty: 0, maxQty: 0, minAmount: 0, maxAmount: 0, priority: 1,
      warehouseId: null, description: '', isDisabled: false,
    });
  }

  addProductSlab(): void {
    this.form.productDiscountSlabs.push({
      freeItemId: '', freeQty: 1, freeItemRate: 0, sameItem: false,
      minQty: 0, maxQty: 0, minAmount: 0, maxAmount: 0, priority: 1,
      warehouseId: null, description: '',
      isRecursive: false, recurseFor: 0, roundFreeQty: false, isDisabled: false,
    });
  }

  ruleTypeLabel(ruleType: number | undefined): string {
    if (ruleType === PricingRuleType.Rate) return 'Rate';
    if (ruleType === PricingRuleType.FreeItem) return 'Free Item';
    return 'Discount';
  }

  ruleValueSummary(rule: PricingRuleDto): string {
    if (rule.ruleType === PricingRuleType.Rate) return `${rule.rate ?? 0}`;
    if (rule.ruleType === PricingRuleType.FreeItem) return `Free Item`;
    if ((rule.discountPercentage ?? 0) > 0) return `${rule.discountPercentage}%`;
    return `${rule.discountAmount ?? 0}`;
  }

  save(): void {
    this.saving.set(true);
    const dto = {
      companyId: this.companyContext.currentCompanyId(),
      title: this.form.title,
      isDisabled: this.form.isDisabled,
      applyOn: this.form.applyOn,
      mixedConditions: this.form.mixedConditions,
      isCumulative: this.form.isCumulative,
      applyRuleOnOtherItem: this.form.applyRuleOnOtherItem,
      otherApplyOn: this.form.applyRuleOnOtherItem ? (this.form.otherApplyOn ?? null) : null,
      otherTargetId: this.form.applyRuleOnOtherItem ? (this.form.otherTargetId ?? null) : null,
      selling: this.form.selling,
      buying: this.form.buying,
      applicableFor: this.form.applicableFor,
      validFrom: this.form.validFrom || null,
      validUpto: this.form.validUpto || null,
      currencyId: this.form.currencyId ?? null,
      targets: this.form.targets,
      parties: this.form.parties,
      priceDiscountSlabs: this.form.priceDiscountSlabs.map((s: any) => ({
        rateOrDiscount: s.rateOrDiscount,
        discountPercentage: Number(s.discountPercentage ?? 0),
        discountAmount: Number(s.discountAmount ?? 0),
        rate: Number(s.rate ?? 0),
        minQty: Number(s.minQty ?? 0),
        maxQty: Number(s.maxQty ?? 0),
        minAmount: Number(s.minAmount ?? 0),
        maxAmount: Number(s.maxAmount ?? 0),
        priority: Number(s.priority ?? 1),
        warehouseId: s.warehouseId || null,
        description: s.description || null,
        isDisabled: !!s.isDisabled,
      })),
      productDiscountSlabs: this.form.productDiscountSlabs
        .filter((s: any) => s.sameItem || s.freeItemId)
        .map((s: any) => ({
          freeItemId: s.sameItem ? null : (s.freeItemId || null),
          freeQty: Number(s.freeQty ?? 1),
          freeItemRate: Number(s.freeItemRate ?? 0),
          sameItem: !!s.sameItem,
          minQty: Number(s.minQty ?? 0),
          maxQty: Number(s.maxQty ?? 0),
          minAmount: Number(s.minAmount ?? 0),
          maxAmount: Number(s.maxAmount ?? 0),
          priority: Number(s.priority ?? 1),
          warehouseId: s.warehouseId || null,
          description: s.description || null,
          isRecursive: !!s.isRecursive,
          recurseFor: Number(s.recurseFor ?? 0),
          roundFreeQty: !!s.roundFreeQty,
          isDisabled: !!s.isDisabled,
        })),
    };

    const req = this.schemeId ? this.service.update(this.schemeId, dto) : this.service.create(dto);
    req.subscribe({
      next: () => {
        this.toaster.success(this.schemeId ? '::SuccessfullyUpdated' : '::SuccessfullySaved');
        this.router.navigate(['/sales/promotional-schemes']);
      },
      error: (err) => { this.saving.set(false); this.toaster.error(extractAbpErrorMessage(err, '::FailedToSavePromotionalScheme')); },
    });
  }
}
