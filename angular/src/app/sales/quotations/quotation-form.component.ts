import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, AbstractControl, FormBuilder, FormArray, FormControl, FormGroup, Validators } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { InvoiceItemGridComponent } from '../sales-invoices/components/invoice-item-grid.component';
import { TaxCalculationService, DocumentTotals } from '../../shared/services/tax-calculation.service';
import { QuotationService } from '../../proxy/sales/quotation.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { PriceListService } from '../../proxy/inventory/price-list.service';
import { PartyDetailsService } from '../../proxy/core/party-details.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';

@Component({
  selector: 'app-quotation-form',
  standalone: true,
  imports: [
    AutoValidationDirective, SaveShortcutDirective, CommonModule, ReactiveFormsModule, PageModule, InvoiceItemGridComponent, LocalizationPipe],
  templateUrl: './quotation-form.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./quotation-form.component.scss'],
})
export class QuotationFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private taxCalc = inject(TaxCalculationService);
  private quotationService = inject(QuotationService);
  private customerService = inject(CustomerService);
  private companyContext = inject(CompanyContextService);
  private priceListService = inject(PriceListService);
  private partyDetailsService = inject(PartyDetailsService);
  private toaster = inject(ToasterService);

  customers = signal<any[]>([]);
  priceLists = signal<any[]>([]);
  prospectId = signal<string>('');
  isEditMode = false;
  entityId: string | null = null;

  form = this.fb.group({
    quotationNumber: [''],
    companyId: ['', Validators.required],
    quotationDate: [new Date(), Validators.required],
    validUntil: [null as Date | null],
    customerId: ['', Validators.required],
    customerName: [''],
    priceListId: [''],
    opportunityId: [''],
    items: this.fb.array([]),
  });

  calcResult: DocumentTotals = this.taxCalc.calculateDocument([], []);

  get items(): FormArray { return this.form.get('items') as FormArray; }

  ngOnInit(): void {
    const cid = this.companyContext.currentCompanyId();
    if (cid && !this.form.get('companyId')?.value) this.form.patchValue({ companyId: cid });

    this.customerService.getList({ skipCount: 0, maxResultCount: 200, sorting: '' }).subscribe(
      res => this.customers.set(res.items ?? [])
    );
    this.priceListService.getList({ skipCount: 0, maxResultCount: 100, sorting: 'name asc' })
      .subscribe({
        next: res => this.priceLists.set((res.items ?? []).filter((p: any) => p.isSelling && p.isActive)),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
      });

    // Check query params for opportunity conversion
    // Per ERPNext commit dc4819e897: restrict customer change if creating from opportunity
    const oppId = this.route.snapshot.queryParamMap.get('opportunityId');
    const custId = this.route.snapshot.queryParamMap.get('customerId');
    const prospectId = this.route.snapshot.queryParamMap.get('prospectId');
    if (oppId) {
      this.form.patchValue({ opportunityId: oppId });
      if (custId) {
        this.form.patchValue({ customerId: custId });
      }
      this.form.get('customerId')?.disable();
    } else if (prospectId) {
      this.prospectId.set(prospectId);
      this.resolveProspectDetails(prospectId);
    }

    // Detect edit mode from route param
    const id = this.route.snapshot.paramMap.get('id');
    if (id) {
      this.isEditMode = true;
      this.entityId = id;
      this.quotationService.get(id).subscribe(q => {
        this.form.patchValue({
          quotationNumber: q.quotationNumber,
          companyId: q.companyId,
          quotationDate: q.issueDate as any,
          validUntil: q.validUntil as any,
          customerId: q.customerId,
          customerName: q.customerName,
          priceListId: q.priceListId ?? '',
          opportunityId: (q as any).opportunityId ?? '',
        });

        // Per ERPNext commit dc4819e897: restrict customer change if creating from opportunity
        if ((q as any).opportunityId) {
          this.form.get('customerId')?.disable();
        }

        // Load items into FormArray
        (q.items ?? []).forEach((item: any) => {
          this.items.push(this.fb.group({
            itemId: [item.itemId],
            itemName: [item.description || item.itemName || ''],
            qty: [item.quantity ?? 0],
            rate: [item.unitPrice ?? 0],
            discountPercent: [0],
            isAlternative: [item.isAlternative ?? false],
            blanketOrderId: [item.blanketOrderId ?? null],
          }));
        });
        this.recalculate();
      });
    }

    this.form.get('customerId')?.valueChanges.subscribe(cid => {
      if (cid && (!this.isEditMode || this.form.get('customerId')?.dirty)) {
        this.resolveCustomerDetails(cid);
      }
    });
  }

  private resolveCustomerDetails(customerId: string): void {
    const companyId = this.form.get('companyId')?.value || undefined;
    this.partyDetailsService.getCustomerDetails({ partyId: customerId, companyId }).subscribe({
      next: (details) => {
        // Price list fallback reset (ERPNext PR #58893)
        this.form.patchValue({ priceListId: details.priceListId ?? '' });
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  resolveProspectDetails(prospectId: string): void {
    this.prospectId.set(prospectId);
    const companyId = this.form.get('companyId')?.value || undefined;
    this.partyDetailsService.getProspectDetails({ partyId: prospectId, companyId }).subscribe({
      next: (details) => {
        const patch: Record<string, unknown> = {
          customerName: details.partyName ?? '',
          priceListId: details.priceListId ?? '',
        };
        if (details.convertedCustomerId && !this.form.get('customerId')?.value) {
          patch['customerId'] = details.convertedCustomerId;
        }
        this.form.patchValue(patch);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  recalculate(): void {
    // Alternative rows are offers, not part of the document total (ERPNext taxes_and_totals).
    this.calcResult = this.calculateRows(this.items.controls.filter(c => !c.get('isAlternative')?.value));
  }

  private calculateRows(rows: AbstractControl[]): DocumentTotals {
    return this.taxCalc.calculateDocument(rows, [], { serverAppliesPricingRules: true });
  }

  save(): void {
    if (this.form.invalid) return;
    this.recalculate();
    const raw = this.form.getRawValue() as any;
    // Map item fields from grid control names to DTO property names
    const rows = this.calculateRows(this.items.controls).rows;
    const dto = {
      ...raw,
      items: (raw.items ?? []).map((item: any, i: number) => ({
        itemId: item.itemId,
        description: item.description || item.itemName || '',
        quantity: item.quantity ?? item.qty ?? 0,
        unitPrice: rows[i].unitPrice,
        isAlternative: !!item.isAlternative,
        blanketOrderId: item.blanketOrderId || null,
      })),
    };

    const request$ = this.isEditMode
      ? this.quotationService.update(this.entityId!, dto)
      : this.quotationService.create(dto);

    request$.subscribe({
      next: (result) => { this.form.markAsPristine(); this.router.navigate(['/sales/quotations', result?.id ?? this.entityId]); },
      error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveQuotation')),
    });
  }

  /** Rows added by the shared item grid don't carry the control; add it on first use. */
  toggleAlternative(row: any, checked: boolean): void {
    const group = row as FormGroup;
    if (!group.get('isAlternative')) group.addControl('isAlternative', new FormControl(false));
    group.get('isAlternative')!.setValue(checked);
    this.form.markAsDirty();
    this.recalculate();
  }

  isAlternative(row: any): boolean { return !!row.get('isAlternative')?.value; }

  cancel(): void { this.router.navigate(['/sales/quotations']); }

  hasUnsavedChanges(): boolean { return this.form.dirty; }

  /**
   * Resolves party field label and search query mode for a Quotation's <c>quotationTo</c> party type
   * per ERPNext PR #63379 (<c>quotation.js</c>): uses customer/lead queries for Customer and Lead,
   * and resets custom party search query to <c>null</c> (default search) for any other party type
   * such as Prospect or CRM Deal.
   */
  static resolvePartyFieldConfigForQuotationTo(
    quotationTo: string | null | undefined,
  ): { label: string; queryType: 'customer' | 'lead' | null } {
    const normalized = quotationTo?.trim() ?? '';
    if (normalized === 'Customer') {
      return { label: 'Customer', queryType: 'customer' };
    }
    if (normalized === 'Lead') {
      return { label: 'Lead', queryType: 'lead' };
    }
    return { label: normalized || 'Party', queryType: null };
  }
}
