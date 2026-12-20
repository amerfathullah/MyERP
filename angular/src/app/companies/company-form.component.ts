import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormBuilder, Validators } from '@angular/forms';
import { Router, ActivatedRoute } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { CompanyService } from '../proxy/core/company.service';
import type { CompanyDto } from '../proxy/core/models';
import { EInvoiceService } from '../proxy/einvoice/einvoice.service';
import { EInvoiceSettingsService } from '../proxy/einvoice/einvoice-settings.service';

import { AutoValidationDirective } from '../shared/directives/auto-validation.directive';

@Component({
  selector: 'app-company-form',
  standalone: true,
  imports: [
    AutoValidationDirective, CommonModule, ReactiveFormsModule, PageModule, LocalizationPipe],
  templateUrl: './company-form.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./company-form.component.scss'],
})
export class CompanyFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private service = inject(CompanyService);
  private einvoiceService = inject(EInvoiceService, { optional: true });
  private einvoiceSettingsService = inject(EInvoiceSettingsService, { optional: true });
  private toaster = inject(ToasterService);

  isEditMode = false;
  entityId: string | null = null;
  searchingTaxpayer = signal(false);
  testingLhdnLogin = signal(false);
  groupCompanies = signal<CompanyDto[]>([]);

  form = this.fb.group({
    name: ['', [Validators.required, Validators.maxLength(256)]],
    shortName: [''],
    taxId: ['', Validators.maxLength(20)],
    registrationNumber: [''],
    sstRegistrationNumber: [''],
    msicCode: [''],
    phone: [''],
    email: ['', Validators.email],
    website: [''],
    address: [''],
    city: [''],
    state: [''],
    postalCode: [''],
    country: ['Malaysia'],
    currencyCode: ['MYR', Validators.required],
    fiscalYearStartMonth: [1],
    parentCompanyId: [null as string | null],
    isGroup: [false],
    isActive: [true],
  });

  months = [
    { value: 1, labelKey: '::January' }, { value: 2, labelKey: '::February' },
    { value: 3, labelKey: '::March' }, { value: 4, labelKey: '::April' },
    { value: 5, labelKey: '::May' }, { value: 6, labelKey: '::June' },
    { value: 7, labelKey: '::July' }, { value: 8, labelKey: '::August' },
    { value: 9, labelKey: '::September' }, { value: 10, labelKey: '::October' },
    { value: 11, labelKey: '::November' }, { value: 12, labelKey: '::December' }];

  ngOnInit(): void {
    this.entityId = this.route.snapshot.paramMap.get('id');
    this.isEditMode = !!this.entityId;

    this.service.getList?.({ skipCount: 0, maxResultCount: 200 }).subscribe({
      next: res => {
        const candidates = (res.items ?? []).filter(c => c.isGroup && c.id !== this.entityId);
        this.groupCompanies.set(candidates);
      },
      error: (err: any) => this.toaster.error(this.extractErrorMessage(err, '::OperationFailed')),
    });

    if (this.isEditMode) {
      this.service.get(this.entityId!).subscribe({
        next: company => {
          this.form.patchValue({
            ...(company as any),
            parentCompanyId: company.parentCompanyId ?? null,
          });
        },
        error: (err: any) => this.toaster.error(this.extractErrorMessage(err, '::OperationFailed')),
      });
    }
  }

  save(): void {
    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }
    const raw = this.form.getRawValue() as any;
    const dto = {
      ...raw,
      parentCompanyId: raw.parentCompanyId || null,
    };

    if (this.isEditMode) {
      this.service.update(this.entityId!, dto).subscribe({
        next: () => { this.form.markAsPristine(); this.toaster.success('::SuccessfullySaved'); this.router.navigate(['/companies']); },
        error: (err: any) => this.toaster.error(this.extractErrorMessage(err, '::SaveFailed')),
      });
    } else {
      this.service.create(dto).subscribe({
        next: (created) => {
          this.form.markAsPristine();
          this.service.setupNewCompany(created.id!).subscribe({
            next: () => { this.toaster.success('::SuccessfullySaved'); this.router.navigate(['/companies']); },
            error: (err: any) => {
              // Company row was created; only the default CoA/warehouses/rules seeding failed.
              // Don't block navigation on it — Setup can be retried from the company list/settings.
              this.toaster.warn(this.extractErrorMessage(err, '::CompanySetupIncomplete'));
              this.router.navigate(['/companies']);
            },
          });
        },
        error: (err: any) => this.toaster.error(this.extractErrorMessage(err, '::SaveFailed')),
      });
    }
  }

  cancel(): void {
    this.router.navigate(['/companies']);
  }

  verifyTaxpayer(): void {
    if (!this.einvoiceService) return;
    const registrationNumber = (this.form.get('registrationNumber')?.value || '').trim();
    const companyName = (this.form.get('name')?.value || '').trim();
    const companyId = this.isEditMode && this.entityId ? this.entityId : undefined;

    if (!registrationNumber && !companyName && !companyId) {
      this.toaster.warn('::EnterSsmOrCompanyNameFirst');
      return;
    }

    this.searchingTaxpayer.set(true);
    this.einvoiceService.searchTaxpayer({
      idType: registrationNumber ? 'BRN' : undefined,
      idValue: registrationNumber || undefined,
      taxpayerName: companyName || undefined,
      companyId,
    }).subscribe({
      next: (res) => {
        this.searchingTaxpayer.set(false);
        if (res.isSuccess && res.tin) {
          this.form.patchValue({ taxId: res.tin });
          if (!res.isPersisted) {
            this.form.get('taxId')?.markAsDirty();
          }
          const tinDisplay = res.name ? `${res.tin} (${res.name})` : (res.tin ?? '');
          this.toaster.success(
            res.isPersisted ? '::TinVerifiedAndSavedMessage' : '::TinVerifiedMessage',
            undefined,
            { messageLocalizationParams: [tinDisplay] }
          );
        } else {
          this.toaster.error(res.errorMessage || '::TaxpayerNotFoundWithCompanyDetails');
        }
      },
      error: (err: any) => {
        this.searchingTaxpayer.set(false);
        this.toaster.error(this.extractErrorMessage(err, '::LhdnTinLookupFailed'));
      },
    });
  }

  /** Per MyInvois public/js/company.js (custom_taxpayer_login): verifies LHDN Taxpayer OAuth token login. */
  testTaxpayerLogin(): void {
    if (!this.einvoiceSettingsService) return;
    this.testingLhdnLogin.set(true);
    this.einvoiceSettingsService.connect().subscribe({
      next: (res) => {
        this.testingLhdnLogin.set(false);
        if (res.isSuccess) {
          this.toaster.success('::AccessTokenFetchedSuccessfully');
        } else {
          this.toaster.error(res.errorMessage || '::FailedToFetchAccessToken');
        }
      },
      error: (err: any) => {
        this.testingLhdnLogin.set(false);
        this.toaster.error(this.extractErrorMessage(err, '::FailedToFetchAccessToken'));
      },
    });
  }

  private extractErrorMessage(err: any, fallback: string): string {
    return err?.error?.error?.data?.detail
      || err?.error?.error?.data?.reason
      || err?.error?.error?.message
      || fallback;
  }

  hasUnsavedChanges(): boolean { return this.form.dirty; }
}