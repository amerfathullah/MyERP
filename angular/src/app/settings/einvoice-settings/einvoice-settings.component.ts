import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { EInvoiceSettingsService } from '../../proxy/einvoice/einvoice-settings.service';
import { EInvoiceService } from '../../proxy/einvoice/einvoice.service';
import type { TaxpayerTinValidationResultDto } from '../../proxy/einvoice/models';
import { ToasterService } from '@abp/ng.theme.shared';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-einvoice-settings',
  standalone: true,
  imports: [CommonModule, FormsModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::EInvoiceSettings' | abpLocalization">
      <!-- Connection Status Card -->
      <div class="card mb-3">
        <div class="card-header d-flex justify-content-between align-items-center">
          <h6 class="mb-0"><i class="fa fa-plug me-2"></i>{{ '::ConnectionStatus' | abpLocalization }}</h6>
          @if (status()) {
            <span class="badge" [class]="status()!.isConnected ? 'bg-success' : status()!.isTokenExpired ? 'bg-warning' : 'bg-secondary'">
              {{ (status()!.isConnected ? '::Connected' : status()!.isTokenExpired ? '::TokenExpired' : '::NotConnected') | abpLocalization }}
            </span>
          }
        </div>
        <div class="card-body">
          @if (isLoading()) {
            <div class="text-center py-3"><div class="spinner-border spinner-border-sm text-primary"></div></div>
          } @else if (status()) {
            <div class="row g-3">
              <div class="col-md-3">
                <small class="text-muted d-block">{{ '::Environment' | abpLocalization }}</small>
                <span class="badge" [class]="status()!.environment === 'Production' ? 'bg-danger' : 'bg-info'">
                  {{ (status()!.environment === 'Production' ? '::Production' : '::Sandbox') | abpLocalization }}
                </span>
                @if (status()!.documentVersion) {
                  <span class="badge bg-secondary ms-1">v{{ status()!.documentVersion }}</span>
                }
              </div>
              <div class="col-md-3">
                <small class="text-muted d-block">{{ '::Credentials' | abpLocalization }}</small>
                <span>{{ status()!.isConfigured ? '✓ ' : '✗ ' }}{{ (status()!.isConfigured ? '::Configured' : '::NotConfigured') | abpLocalization }}</span>
              </div>
              <div class="col-md-3">
                <small class="text-muted d-block">{{ '::Certificate' | abpLocalization }}</small>
                <span>{{ status()!.isCertificateConfigured ? '✓ ' : '✗ ' }}{{ (status()!.isCertificateConfigured ? '::Uploaded' : '::NotUploaded') | abpLocalization }}</span>
              </div>
              <div class="col-md-3">
                <small class="text-muted d-block">{{ '::TokenExpires' | abpLocalization }}</small>
                <span>{{ status()!.tokenExpiresAt ? (status()!.tokenExpiresAt | date:'dd/MM/yyyy HH:mm') : '—' }}</span>
              </div>
            </div>
          }
        </div>
      </div>

      <!-- Credentials Form -->
      <div class="card mb-3">
        <div class="card-header"><h6 class="mb-0"><i class="fa fa-key me-2"></i>{{ '::APICredentials' | abpLocalization }}</h6></div>
        <div class="card-body">
          <div class="row g-3">
            <div class="col-md-3">
              <label class="form-label">{{ '::Environment' | abpLocalization }}</label>
              <select class="form-select" [(ngModel)]="credentials.environment">
                <option value="Sandbox">{{ '::SandboxTesting' | abpLocalization }}</option>
                <option value="Production">{{ '::Production' | abpLocalization }}</option>
              </select>
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::EInvoiceDocumentVersion' | abpLocalization }}</label>
              <select class="form-select" [(ngModel)]="credentials.documentVersion">
                <option value="1.0">{{ '::EInvoiceVersion10' | abpLocalization }}</option>
                <option value="1.1">{{ '::EInvoiceVersion11' | abpLocalization }}</option>
              </select>
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::ClientId' | abpLocalization }}</label>
              <input type="text" class="form-control" [(ngModel)]="credentials.clientId" [placeholder]="'::Placeholder:LhdnClientId' | abpLocalization">
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::ClientSecret' | abpLocalization }}</label>
              <input type="password" class="form-control" [(ngModel)]="credentials.clientSecret" [placeholder]="'::Placeholder:LeaveBlankToKeepExisting' | abpLocalization">
            </div>
          </div>
          @if (isMissingCertificateForSignedVersion()) {
            <div class="alert alert-warning py-2 px-3 small mt-3 mb-0">
              <i class="fa fa-triangle-exclamation me-1"></i>{{ '::CertificateRequiredForV11' | abpLocalization }}
            </div>
          }
          <div class="mt-3 d-flex gap-2">
            <button class="btn btn-primary" (click)="saveCredentials()" [disabled]="isSaving()">
              <i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}
            </button>
            <button class="btn btn-success" (click)="connect()" [disabled]="isConnecting() || !credentials.clientId">
              @if (isConnecting()) {
                <span class="spinner-border spinner-border-sm me-1"></span>
              } @else {
                <i class="fa fa-plug me-1"></i>
              }
              {{ '::Connect' | abpLocalization }}
            </button>
          </div>
        </div>
      </div>

      <!-- Digital Certificate -->
      <div class="card mb-3">
        <div class="card-header"><h6 class="mb-0"><i class="fa fa-certificate me-2"></i>{{ '::DigitalCertificate' | abpLocalization }}</h6></div>
        <div class="card-body">
          <p class="text-muted small mb-3">{{ '::DigitalCertificateHelp' | abpLocalization }}</p>
          <div class="row g-3">
            <div class="col-md-6">
              <label class="form-label">{{ '::CertificateFilePfxP12' | abpLocalization }}</label>
              <input type="file" class="form-control" accept=".pfx,.p12" (change)="onCertificateSelected($event)">
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ '::CertificatePassword' | abpLocalization }}</label>
              <input type="password" class="form-control" [(ngModel)]="certPassword" [placeholder]="'::Placeholder:PfxPassword' | abpLocalization">
            </div>
            <div class="col-md-2 d-flex align-items-end">
              <button class="btn btn-primary w-100" (click)="uploadCertificate()" [disabled]="!certBase64 || isUploading()">
                <i class="fa fa-upload me-1"></i>{{ '::Upload' | abpLocalization }}
              </button>
            </div>
          </div>
        </div>
      </div>

      <!-- TIN Lookup -->
      <div class="card mb-3">
        <div class="card-header"><h6 class="mb-0"><i class="fa fa-search me-2"></i>{{ '::TINLookup' | abpLocalization }}</h6></div>
        <div class="card-body">
          <p class="text-muted small mb-3">{{ '::TinLookupSearchHelp' | abpLocalization }}</p>
          <div class="row g-3">
            <div class="col-md-3">
              <label class="form-label">{{ '::IdType' | abpLocalization }}</label>
              <select class="form-select" [(ngModel)]="searchIdType">
                <option value="BRN">{{ '::BusinessRegistrationBrn' | abpLocalization }}</option>
                <option value="NRIC">{{ '::MyKadNric' | abpLocalization }}</option>
                <option value="PASSPORT">{{ '::Passport' | abpLocalization }}</option>
                <option value="ARMY">{{ '::ArmyId' | abpLocalization }}</option>
              </select>
            </div>
            <div class="col-md-5">
              <label class="form-label">{{ '::IdValue' | abpLocalization }}</label>
              <input type="text" class="form-control" [(ngModel)]="searchIdValue" [placeholder]="'::Placeholder:TinExample' | abpLocalization">
            </div>
            <div class="col-md-2 d-flex align-items-end">
              <button class="btn btn-outline-primary w-100" (click)="searchTaxpayer()" [disabled]="!searchIdValue.trim() || isSearching()">
                <i class="fa fa-search me-1"></i>{{ '::SearchButton' | abpLocalization }}
              </button>
            </div>
            <div class="col-md-2 d-flex align-items-end">
              @if (searchResult()) {
                @if (searchResult()!.isSuccess) {
                  <div class="text-success">
                    <strong>{{ searchResult()!.tin }}</strong><br>
                    <small>{{ searchResult()!.name }}</small>
                  </div>
                } @else {
                  <div class="text-danger small">{{ searchResult()!.errorMessage }}</div>
                }
              }
            </div>
          </div>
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
              <input type="text" class="form-control" [(ngModel)]="validateTinValue" placeholder="C2584563200">
            </div>
            <div class="col-md-2">
              <label class="form-label">{{ '::IdType' | abpLocalization }}</label>
              <select class="form-select" [(ngModel)]="validateIdType">
                <option value="BRN">{{ '::BusinessRegistrationBrn' | abpLocalization }}</option>
                <option value="NRIC">{{ '::MyKadNric' | abpLocalization }}</option>
                <option value="PASSPORT">{{ '::Passport' | abpLocalization }}</option>
                <option value="ARMY">{{ '::ArmyId' | abpLocalization }}</option>
              </select>
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ '::IdValue' | abpLocalization }}</label>
              <input type="text" class="form-control" [(ngModel)]="validateIdValue" [placeholder]="'::Placeholder:TinExample' | abpLocalization">
            </div>
            <div class="col-md-3 d-flex align-items-end">
              <button class="btn btn-outline-success w-100" (click)="validateTaxpayerTin()" [disabled]="!validateTinValue.trim() || !validateIdValue.trim() || isValidatingTin()">
                @if (isValidatingTin()) { <i class="fa fa-spinner fa-spin me-1"></i> } @else { <i class="fa fa-check me-1"></i> }
                {{ '::ValidateTin' | abpLocalization }}
              </button>
            </div>
          </div>
          @if (tinValidationResult(); as vr) {
            <div class="alert py-2 mt-3 mb-0 small" [class.alert-success]="vr.isValid" [class.alert-danger]="!vr.isValid">
              @if (vr.isValid) {
                <i class="fa fa-circle-check me-1"></i>{{ '::TinValid' | abpLocalization }} ({{ vr.tin }})
              } @else {
                <i class="fa fa-circle-xmark me-1"></i>{{ vr.errorMessage || ('::TinInvalid' | abpLocalization) }}
              }
            </div>
          }
        </div>
      </div>
    </abp-page>
  `,
})
export class EInvoiceSettingsComponent implements OnInit {
  private einvoiceService = inject(EInvoiceSettingsService);
  private eInvoiceApi = inject(EInvoiceService, { optional: true });
  private toaster = inject(ToasterService);

  status = signal<any>(null);
  isLoading = signal(true);
  isSaving = signal(false);
  isConnecting = signal(false);
  isUploading = signal(false);
  isSearching = signal(false);
  searchResult = signal<any>(null);
  isValidatingTin = signal(false);
  tinValidationResult = signal<TaxpayerTinValidationResultDto | null>(null);

  credentials = { clientId: '', clientSecret: '', environment: 'Sandbox', documentVersion: '1.0' };
  certBase64 = '';
  certPassword = '';
  searchIdType = 'BRN';
  searchIdValue = '';
  validateTinValue = '';
  validateIdType = 'BRN';
  validateIdValue = '';

  ngOnInit() {
    this.loadStatus();
  }

  isMissingCertificateForSignedVersion(): boolean {
    const version = this.credentials.documentVersion || this.status()?.documentVersion;
    return version === '1.1' && !this.status()?.isCertificateConfigured;
  }

  loadStatus() {
    this.isLoading.set(true);
    this.einvoiceService.getConnectionStatus().subscribe({
      next: (res) => {
        this.status.set(res);
        if (res.clientId) this.credentials.clientId = res.clientId;
        if (res.environment) this.credentials.environment = res.environment;
        if (res.documentVersion) this.credentials.documentVersion = res.documentVersion;
        this.isLoading.set(false);
      },
      error: (err: any) => { this.isLoading.set(false); this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); },
    });
  }

  saveCredentials() {
    this.isSaving.set(true);
    this.einvoiceService.saveCredentials({
      clientId: this.credentials.clientId.trim(),
      clientSecret: this.credentials.clientSecret,
      environment: this.credentials.environment,
      documentVersion: this.credentials.documentVersion,
    } as any).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullySaved');
        this.credentials.clientSecret = '';
        this.isSaving.set(false);
        this.loadStatus();
      },
      error: (err: any) => { this.isSaving.set(false); this.toaster.error(extractAbpErrorMessage(err, '::SaveFailed')); },
    });
  }

  connect() {
    this.isConnecting.set(true);
    this.einvoiceService.connect().subscribe({
      next: (res: any) => {
        if (res.isSuccess) {
          this.toaster.success('::SuccessfullyUpdated');
        } else {
          this.toaster.error(res.errorMessage || '::ConnectionFailed');
        }
        this.isConnecting.set(false);
        this.loadStatus();
      },
      error: (err: any) => { this.isConnecting.set(false); this.toaster.error(extractAbpErrorMessage(err, '::ConnectionFailed')); },
    });
  }

  onCertificateSelected(event: Event) {
    const input = event.target as HTMLInputElement;
    if (!input.files?.length) return;
    const file = input.files[0];
    const reader = new FileReader();
    reader.onload = () => {
      const base64 = (reader.result as string).split(',')[1];
      this.certBase64 = base64;
    };
    reader.readAsDataURL(file);
  }

  uploadCertificate() {
    this.isUploading.set(true);
    this.einvoiceService.saveCertificate({
      certificateBase64: this.certBase64,
      certificatePassword: this.certPassword || null,
    } as any).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullyUpdated');
        this.isUploading.set(false);
        this.certBase64 = '';
        this.certPassword = '';
        this.loadStatus();
      },
      error: (err: any) => { this.isUploading.set(false); this.toaster.error(extractAbpErrorMessage(err, '::UploadFailed')); },
    });
  }

  searchTaxpayer() {
    this.isSearching.set(true);
    this.searchResult.set(null);
    this.einvoiceService.searchTaxpayer(this.searchIdType, this.searchIdValue.trim()).subscribe({
      next: (res) => { this.searchResult.set(res); this.isSearching.set(false); },
      error: (err: any) => { this.isSearching.set(false); this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); },
    });
  }

  validateTaxpayerTin() {
    if (!this.eInvoiceApi) return;
    this.isValidatingTin.set(true);
    this.tinValidationResult.set(null);
    this.eInvoiceApi.validateTaxpayerTin({
      tin: this.validateTinValue.trim(),
      idType: this.validateIdType,
      idValue: this.validateIdValue.trim(),
    }).subscribe({
      next: (res) => { this.tinValidationResult.set(res); this.isValidatingTin.set(false); },
      error: (err: any) => { this.isValidatingTin.set(false); this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); },
    });
  }
}
