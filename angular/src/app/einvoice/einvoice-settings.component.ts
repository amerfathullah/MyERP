import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormsModule, FormBuilder, Validators } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { EInvoiceSettingsService } from '../proxy/einvoice/einvoice-settings.service';
import { EInvoiceService } from '../proxy/einvoice/einvoice.service';
import type { EInvoiceConnectionStatusDto, TaxpayerTinValidationResultDto } from '../proxy/einvoice/models';
import { extractAbpErrorMessage } from '../shared/utils/abp-error.util';

@Component({
  selector: 'app-einvoice-settings',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, FormsModule, RouterLink, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::EInvoiceSettings' | abpLocalization">
      <!-- Connection status card -->
      <div class="card mb-4">
        <div class="card-header d-flex justify-content-between align-items-center">
          <h6 class="mb-0"><i class="fa fa-plug me-2"></i>{{ '::LhdnMyInvoisConnection' | abpLocalization }}</h6>
          <button class="btn btn-outline-primary btn-sm" (click)="loadStatus()" [disabled]="statusLoading()">
            @if (statusLoading()) { <i class="fa fa-spinner fa-spin me-1"></i> }
            {{ '::RefreshStatus' | abpLocalization }}
          </button>
        </div>
        <div class="card-body">
          @if (status()) {
            <div class="row g-2">
              <div class="col-auto">
                <span class="badge" [class.bg-success]="status()!.isConnected" [class.bg-danger]="!status()!.isConnected">
                  <i class="fa" [class.fa-check-circle]="status()!.isConnected" [class.fa-times-circle]="!status()!.isConnected"></i>
                  {{ (status()!.isConnected ? '::Connected' : '::Disconnected') | abpLocalization }}
                </span>
              </div>
              <div class="col-auto">
                <span class="badge bg-secondary">{{ status()!.environment || ('::Unknown' | abpLocalization) }}</span>
              </div>
              @if (status()!.documentVersion) {
                <div class="col-auto">
                  <span class="badge bg-info text-dark">v{{ status()!.documentVersion }}</span>
                </div>
              }
              @if (status()!.tokenExpiresAt) {
                <div class="col-auto small text-muted">
                  {{ '::TokenExpires' | abpLocalization }}: {{ status()!.tokenExpiresAt | date:'dd/MM/yyyy HH:mm' }}
                  @if (status()!.isTokenExpired) { <span class="badge bg-danger ms-1">{{ '::Expired' | abpLocalization }}</span> }
                </div>
              }
              @if (status()!.isCertificateConfigured) {
                <div class="col-auto"><span class="badge bg-success"><i class="fa fa-certificate me-1"></i>{{ '::CertificateOk' | abpLocalization }}</span></div>
              } @else {
                <div class="col-auto"><span class="badge bg-warning text-dark"><i class="fa fa-exclamation me-1"></i>{{ '::NoCertificate' | abpLocalization }}</span></div>
              }
            </div>
            <div class="mt-3">
              <button class="btn btn-success btn-sm" (click)="testConnect()" [disabled]="connecting()">
                @if (connecting()) { <i class="fa fa-spinner fa-spin me-1"></i> }
                {{ '::TestConnection' | abpLocalization }}
              </button>
            </div>
          }
        </div>
      </div>

      <!-- Credentials -->
      <div class="card mb-4">
        <div class="card-header"><h6 class="mb-0"><i class="fa fa-key me-2"></i>{{ '::ApiCredentials' | abpLocalization }}</h6></div>
        <div class="card-body">
          <form [formGroup]="credForm" (ngSubmit)="saveCredentials()">
            <div class="row g-3">
              <div class="col-md-4">
                <label class="form-label">{{ '::ClientId' | abpLocalization }} *</label>
                <input class="form-control font-monospace" formControlName="clientId" [placeholder]="'::Placeholder:MyInvoisClientId' | abpLocalization" />
              </div>
              <div class="col-md-4">
                <label class="form-label">{{ '::ClientSecret' | abpLocalization }}</label>
                <input type="password" class="form-control font-monospace" formControlName="clientSecret" [placeholder]="'::Placeholder:LeaveBlankToKeep' | abpLocalization" />
              </div>
              <div class="col-md-2">
                <label class="form-label">{{ '::Environment' | abpLocalization }}</label>
                <select class="form-select" formControlName="environment">
                  <option value="Sandbox">{{ '::Sandbox' | abpLocalization }}</option>
                  <option value="Production">{{ '::Production' | abpLocalization }}</option>
                </select>
              </div>
              <div class="col-md-2">
                <label class="form-label">{{ '::EInvoiceDocumentVersion' | abpLocalization }}</label>
                <select class="form-select" formControlName="documentVersion">
                  <option value="1.0">{{ '::EInvoiceVersion10' | abpLocalization }}</option>
                  <option value="1.1">{{ '::EInvoiceVersion11' | abpLocalization }}</option>
                </select>
              </div>
            </div>
            @if (isMissingCertificateForSignedVersion()) {
              <div class="alert alert-warning py-2 px-3 small mt-3 mb-0">
                <i class="fa fa-triangle-exclamation me-1"></i>{{ '::CertificateRequiredForV11' | abpLocalization }}
              </div>
            }
            <div class="mt-3">
              <button type="submit" class="btn btn-primary btn-sm" [disabled]="credForm.invalid || savingCreds()">
                @if (savingCreds()) { <i class="fa fa-spinner fa-spin me-1"></i> }
                {{ '::SaveCredentials' | abpLocalization }}
              </button>
            </div>
          </form>
        </div>
      </div>

      <!-- Certificate -->
      <div class="card mb-4">
        <div class="card-header"><h6 class="mb-0"><i class="fa fa-certificate me-2"></i>{{ '::DigitalCertificateX509' | abpLocalization }}</h6></div>
        <div class="card-body">
          <form [formGroup]="certForm" (ngSubmit)="saveCertificate()">
            <div class="row g-3">
              <div class="col-md-6">
                <label class="form-label">{{ '::CertificateFilePfxP12' | abpLocalization }}</label>
                <input type="file" class="form-control" accept=".pfx,.p12" (change)="onCertificateFileSelected($event)" />
              </div>
              <div class="col-md-6">
                <label class="form-label">{{ '::CertificatePassword' | abpLocalization }}</label>
                <input type="password" class="form-control" formControlName="certificatePassword" />
              </div>
              <div class="col-12">
                <label class="form-label">{{ '::CertificateBase64Pfx' | abpLocalization }} *</label>
                <textarea class="form-control font-monospace" formControlName="certificateBase64" rows="3"
                  [placeholder]="'::Placeholder:Base64PfxCertificate' | abpLocalization"></textarea>
              </div>
            </div>
            <div class="mt-3">
              <button type="submit" class="btn btn-primary btn-sm" [disabled]="certForm.invalid || savingCert()">
                @if (savingCert()) { <i class="fa fa-spinner fa-spin me-1"></i> }
                {{ '::UploadCertificate' | abpLocalization }}
              </button>
            </div>
          </form>
        </div>
      </div>

      <!-- TIN Lookup -->
      <div class="card mb-4">
        <div class="card-header"><h6 class="mb-0"><i class="fa fa-search me-2"></i>{{ '::TaxpayerTinLookup' | abpLocalization }}</h6></div>
        <div class="card-body">
          <div class="row g-3">
            <div class="col-md-3">
              <label class="form-label">{{ '::IdType' | abpLocalization }}</label>
              <select class="form-select" [(ngModel)]="tinIdType">
                <option value="BRN">{{ '::BrnBusinessRegistration' | abpLocalization }}</option>
                <option value="NRIC">{{ '::NricNationalId' | abpLocalization }}</option>
                <option value="PASSPORT">{{ '::Passport' | abpLocalization }}</option>
                <option value="ARMY">{{ '::ArmyId' | abpLocalization }}</option>
              </select>
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::IdValue' | abpLocalization }}</label>
              <input class="form-control" [(ngModel)]="tinIdValue" [placeholder]="'::Placeholder:TaxpayerIdValueSample' | abpLocalization" />
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ '::TaxpayerName' | abpLocalization }}</label>
              <input class="form-control" [(ngModel)]="tinTaxpayerName" placeholder="e.g. Acme Sdn Bhd" />
            </div>
            <div class="col-md-2 d-flex align-items-end">
              <button class="btn btn-outline-primary w-100" (click)="lookupTin()" [disabled]="(!tinIdValue.trim() && !tinTaxpayerName.trim()) || tinSearching()">
                @if (tinSearching()) { <i class="fa fa-spinner fa-spin me-1"></i> }
                {{ '::Lookup' | abpLocalization }}
              </button>
            </div>
          </div>
          @if (tinResult()) {
            <div class="mt-3 p-3 rounded"
              [class.bg-success-subtle]="tinResult()!.isSuccess"
              [class.bg-danger-subtle]="!tinResult()!.isSuccess">
              @if (tinResult()!.isSuccess) {
                <div><strong>{{ '::TIN' | abpLocalization }}:</strong> <code>{{ tinResult()!.tin }}</code></div>
                <div><strong>{{ '::Name' | abpLocalization }}:</strong> {{ tinResult()!.name }}</div>
              } @else {
                <div class="text-danger">{{ tinResult()!.errorMessage }}</div>
              }
            </div>
          }
        </div>
      </div>

      <!-- Validate TIN -->
      <div class="card">
        <div class="card-header"><h6 class="mb-0"><i class="fa fa-check-circle me-2"></i>{{ '::ValidateTin' | abpLocalization }}</h6></div>
        <div class="card-body">
          <p class="text-muted small mb-3">{{ '::ValidateTinHelp' | abpLocalization }}</p>
          <div class="row g-3">
            <div class="col-md-3">
              <label class="form-label">{{ '::Tin' | abpLocalization }}</label>
              <input class="form-control" [(ngModel)]="validateTinValue" placeholder="C2584563200" />
            </div>
            <div class="col-md-2">
              <label class="form-label">{{ '::IdType' | abpLocalization }}</label>
              <select class="form-select" [(ngModel)]="validateIdType">
                <option value="BRN">{{ '::BrnBusinessRegistration' | abpLocalization }}</option>
                <option value="NRIC">{{ '::NricNationalId' | abpLocalization }}</option>
                <option value="PASSPORT">{{ '::Passport' | abpLocalization }}</option>
                <option value="ARMY">{{ '::ArmyId' | abpLocalization }}</option>
              </select>
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ '::IdValue' | abpLocalization }}</label>
              <input class="form-control" [(ngModel)]="validateIdValue" [placeholder]="'::Placeholder:TaxpayerIdValueSample' | abpLocalization" />
            </div>
            <div class="col-md-3 d-flex align-items-end">
              <button class="btn btn-outline-success w-100" (click)="validateTaxpayerTin()" [disabled]="!validateTinValue.trim() || !validateIdValue.trim() || tinValidating()">
                @if (tinValidating()) { <i class="fa fa-spinner fa-spin me-1"></i> }
                {{ '::ValidateTin' | abpLocalization }}
              </button>
            </div>
          </div>
          @if (tinValidationResult(); as vr) {
            <div class="mt-3 p-3 rounded small"
              [class.bg-success-subtle]="vr.isValid"
              [class.bg-danger-subtle]="!vr.isValid">
              @if (vr.isValid) {
                <span class="text-success"><i class="fa fa-circle-check me-1"></i>{{ '::TinValid' | abpLocalization }} (<code>{{ vr.tin }}</code>)</span>
              } @else {
                <span class="text-danger"><i class="fa fa-circle-xmark me-1"></i>{{ vr.errorMessage || ('::TinInvalid' | abpLocalization) }}</span>
              }
            </div>
          }
        </div>
      </div>

      <div class="mt-3">
        <a class="btn btn-secondary" routerLink="/einvoice">← {{ '::BackToSubmissions' | abpLocalization }}</a>
      </div>
    </abp-page>
  `,
})
export class EInvoiceSettingsComponent implements OnInit {
  private settingsService = inject(EInvoiceSettingsService);
  private eInvoiceApi = inject(EInvoiceService, { optional: true });
  private fb = inject(FormBuilder);
  private toaster = inject(ToasterService);
  private localization = inject(LocalizationService);

  status = signal<EInvoiceConnectionStatusDto | null>(null);
  statusLoading = signal(false);
  connecting = signal(false);
  savingCreds = signal(false);
  savingCert = signal(false);
  tinSearching = signal(false);
  tinResult = signal<any>(null);
  tinValidating = signal(false);
  tinValidationResult = signal<TaxpayerTinValidationResultDto | null>(null);
  tinIdType = 'BRN';
  tinIdValue = '';
  tinTaxpayerName = '';
  validateTinValue = '';
  validateIdType = 'BRN';
  validateIdValue = '';

  credForm = this.fb.group({
    clientId: ['', Validators.required],
    clientSecret: [''],
    environment: ['Sandbox', Validators.required],
    documentVersion: ['1.0'],
  });

  certForm = this.fb.group({
    certificateBase64: ['', Validators.required],
    certificatePassword: [''],
  });

  ngOnInit(): void { this.loadStatus(); }

  isMissingCertificateForSignedVersion(): boolean {
    const version = this.credForm.get('documentVersion')?.value ?? this.status()?.documentVersion;
    return version === '1.1' && !this.status()?.isCertificateConfigured;
  }

  loadStatus(): void {
    this.statusLoading.set(true);
    this.settingsService.getConnectionStatus().subscribe({
      next: s => {
        this.status.set(s);
        this.credForm.patchValue({
          clientId: s?.clientId ?? this.credForm.get('clientId')?.value ?? '',
          environment: s?.environment || 'Sandbox',
          documentVersion: s?.documentVersion || (s?.isCertificateConfigured ? '1.1' : '1.0'),
        });
        this.statusLoading.set(false);
      },
      error: (err: any) => {
        this.statusLoading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  testConnect(): void {
    this.connecting.set(true);
    this.settingsService.connect().subscribe({
      next: r => {
        if (r.isSuccess) {
          this.toaster.success('::ConnectionSuccessful');
          this.loadStatus();
        } else {
          this.toaster.error(r.errorMessage ?? '::ConnectionFailed');
        }
        this.connecting.set(false);
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, '::ConnectionFailed'));
        this.connecting.set(false);
      },
    });
  }

  saveCredentials(): void {
    if (this.credForm.invalid) return;
    this.savingCreds.set(true);
    const val = this.credForm.getRawValue() as any;
    this.settingsService.saveCredentials({
      clientId: (val.clientId || '').trim(),
      clientSecret: val.clientSecret || '',
      environment: val.environment || 'Sandbox',
      documentVersion: val.documentVersion || '1.0',
    } as any).subscribe({
      next: () => {
        this.toaster.success('::CredentialsSaved');
        this.credForm.patchValue({ clientSecret: '' });
        this.savingCreds.set(false);
        this.loadStatus();
      },
      error: (err: any) => { this.toaster.error(extractAbpErrorMessage(err, '::SaveFailed')); this.savingCreds.set(false); },
    });
  }

  onCertificateFileSelected(event: Event): void {
    const input = event.target as HTMLInputElement;
    if (!input.files?.length) return;
    const file = input.files[0];
    const reader = new FileReader();
    reader.onload = () => {
      const result = String(reader.result ?? '');
      const base64 = result.includes(',') ? result.split(',')[1] : result;
      this.certForm.patchValue({ certificateBase64: base64 });
    };
    reader.readAsDataURL(file);
  }

  saveCertificate(): void {
    if (this.certForm.invalid) return;
    this.savingCert.set(true);
    const val = this.certForm.getRawValue() as any;
    this.settingsService.saveCertificate(val).subscribe({
      next: () => {
        this.toaster.success('::CertificateUploaded');
        this.certForm.reset({ certificateBase64: '', certificatePassword: '' });
        this.savingCert.set(false);
        this.loadStatus();
      },
      error: (err: any) => { this.toaster.error(extractAbpErrorMessage(err, '::UploadFailed')); this.savingCert.set(false); },
    });
  }

  lookupTin(): void {
    const trimmed = this.tinIdValue.trim();
    const trimmedName = this.tinTaxpayerName.trim();
    if (!trimmed && !trimmedName) return;
    this.tinSearching.set(true);
    this.tinResult.set(null);
    const req$ = trimmedName
      ? this.settingsService.searchTaxpayer(trimmed ? this.tinIdType : undefined, trimmed || undefined, trimmedName)
      : this.settingsService.searchTaxpayer(this.tinIdType, trimmed);
    req$.subscribe({
      next: r => { this.tinResult.set(r); this.tinSearching.set(false); },
      error: (err: any) => {
        this.tinResult.set({ isSuccess: false, errorMessage: extractAbpErrorMessage(err, this.localization.instant('::LookupFailed')) });
        this.tinSearching.set(false);
      },
    });
  }

  validateTaxpayerTin(): void {
    if (!this.eInvoiceApi) return;
    const tin = this.validateTinValue.trim();
    const idVal = this.validateIdValue.trim();
    if (!tin || !idVal) return;
    this.tinValidating.set(true);
    this.tinValidationResult.set(null);
    this.eInvoiceApi.validateTaxpayerTin({
      tin,
      idType: this.validateIdType,
      idValue: idVal,
    }).subscribe({
      next: r => { this.tinValidationResult.set(r); this.tinValidating.set(false); },
      error: (err: any) => {
        this.tinValidationResult.set({ isValid: false, errorMessage: extractAbpErrorMessage(err, this.localization.instant('::OperationFailed')) });
        this.tinValidating.set(false);
      },
    });
  }
}
