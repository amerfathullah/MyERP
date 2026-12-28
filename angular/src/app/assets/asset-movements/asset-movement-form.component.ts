import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormBuilder, Validators } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { AssetMovementService } from '../../proxy/assets/asset-movement.service';
import { AssetService } from '../../proxy/assets/asset.service';
import { LocationService } from '../../proxy/assets/location.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { AssetMovementPurpose } from '../../proxy/assets/asset-movement-purpose.enum';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { AssetDto, LocationDto } from '../../proxy/assets/models';
import type { EmployeeDto } from '../../proxy/human-resources/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

@Component({
  selector: 'app-asset-movement-form',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, RouterLink, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::NewAssetMovement' | abpLocalization">
      <div class="card">
        <div class="card-body">
          <form [formGroup]="form" (ngSubmit)="save()">
            <div class="row g-3">
              <div class="col-md-6">
                <label class="form-label">{{ '::Asset' | abpLocalization }} *</label>
                <select class="form-select" formControlName="assetId" (change)="onAssetChange()">
                  <option value="">— Select Asset —</option>
                  @for (a of assets(); track a.id) {
                    <option [value]="a.id">{{ a.assetName }}</option>
                  }
                </select>
              </div>
              <div class="col-md-3">
                <label class="form-label">{{ '::Purpose' | abpLocalization }} *</label>
                <select class="form-select" formControlName="purpose">
                  <option [ngValue]="AssetMovementPurpose.Transfer">Transfer</option>
                  <option [ngValue]="AssetMovementPurpose.Issue">Issue</option>
                  <option [ngValue]="AssetMovementPurpose.Receipt">Receipt</option>
                  <option [ngValue]="AssetMovementPurpose.TransferAndIssue">{{ '::TransferAndIssue' | abpLocalization }}</option>
                </select>
              </div>
              <div class="col-md-3">
                <label class="form-label">{{ '::Date' | abpLocalization }} *</label>
                <input type="date" class="form-control" formControlName="transactionDate" />
              </div>
              <div class="col-md-6">
                <label class="form-label">{{ '::FromLocation' | abpLocalization }}</label>
                <select class="form-select" formControlName="sourceLocationId">
                  <option [ngValue]="null">—</option>
                  @for (loc of locations(); track loc.id) {
                    <option [ngValue]="loc.id">{{ loc.locationName }}</option>
                  }
                </select>
              </div>
              <div class="col-md-6">
                <label class="form-label">
                  {{ '::ToLocation' | abpLocalization }}
                  @if (isTargetLocationRequired()) { * }
                </label>
                <select class="form-select" formControlName="targetLocationId">
                  <option [ngValue]="null">—</option>
                  @for (loc of locations(); track loc.id) {
                    <option [ngValue]="loc.id">{{ loc.locationName }}</option>
                  }
                </select>
              </div>
              <div class="col-md-6">
                <label class="form-label">{{ '::FromEmployee' | abpLocalization }}</label>
                <select class="form-select" formControlName="sourceEmployeeId">
                  <option [ngValue]="null">—</option>
                  @for (emp of employees(); track emp.id) {
                    <option [ngValue]="emp.id">{{ emp.fullName || emp.firstName || emp.employeeId }}</option>
                  }
                </select>
              </div>
              <div class="col-md-6">
                <label class="form-label">
                  {{ '::ToEmployee' | abpLocalization }}
                  @if (isTargetEmployeeRequired()) { * }
                </label>
                <select class="form-select" formControlName="targetEmployeeId">
                  <option [ngValue]="null">—</option>
                  @for (emp of employees(); track emp.id) {
                    <option [ngValue]="emp.id">{{ emp.fullName || emp.firstName || emp.employeeId }}</option>
                  }
                </select>
              </div>
            </div>
            <hr />
            <div class="d-flex gap-2">
              <button type="submit" class="btn btn-primary" [disabled]="form.invalid || isSaving()">
                @if (isSaving()) { <i class="fa fa-spinner fa-spin me-1"></i> }
                {{ '::Save' | abpLocalization }}
              </button>
              <a class="btn btn-secondary" routerLink="/assets/movements">{{ '::Cancel' | abpLocalization }}</a>
            </div>
          </form>
        </div>
      </div>
    </abp-page>
  `,
})
export class AssetMovementFormComponent implements OnInit {
  private service = inject(AssetMovementService);
  private assetService = inject(AssetService);
  private locationService = inject(LocationService);
  private employeeService = inject(EmployeeService, { optional: true });
  private companyContext = inject(CompanyContextService);
  private fb = inject(FormBuilder);
  private router = inject(Router);
  private toaster = inject(ToasterService);

  readonly AssetMovementPurpose = AssetMovementPurpose;

  assets = signal<AssetDto[]>([]);
  locations = signal<LocationDto[]>([]);
  employees = signal<EmployeeDto[]>([]);
  isSaving = signal(false);

  form = this.fb.group({
    assetId: ['', Validators.required],
    purpose: [AssetMovementPurpose.Transfer, Validators.required],
    transactionDate: [todayLocalDate(), Validators.required],
    sourceLocationId: [null as string | null],
    targetLocationId: [null as string | null],
    sourceEmployeeId: [null as string | null],
    targetEmployeeId: [null as string | null],
  });

  ngOnInit(): void {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.assetService.getList({ companyId, skipCount: 0, maxResultCount: 200 } as any).subscribe(r => {
      this.assets.set(r.items ?? []);
    });
    this.locationService.getList({ skipCount: 0, maxResultCount: 1000, sorting: '' }).subscribe(r => {
      this.locations.set(r.items ?? []);
    });
    this.employeeService?.getList({ companyId, skipCount: 0, maxResultCount: 200 }).subscribe(r => {
      this.employees.set(r.items ?? []);
    });
  }

  onAssetChange(): void {
    const assetId = this.form.get('assetId')?.value;
    const asset = this.assets().find(a => a.id === assetId);
    if (!asset) return;
    this.form.patchValue({
      sourceLocationId: asset.locationId ?? null,
      sourceEmployeeId: asset.custodianEmployeeId ?? null,
    });
  }

  isTargetLocationRequired(): boolean {
    const purpose = Number(this.form.get('purpose')?.value);
    return (
      purpose === AssetMovementPurpose.Transfer ||
      purpose === AssetMovementPurpose.Receipt ||
      purpose === AssetMovementPurpose.TransferAndIssue
    );
  }

  isTargetEmployeeRequired(): boolean {
    const purpose = Number(this.form.get('purpose')?.value);
    return purpose === AssetMovementPurpose.Issue || purpose === AssetMovementPurpose.TransferAndIssue;
  }

  save(): void {
    if (this.form.invalid) return;
    this.isSaving.set(true);
    const val = this.form.getRawValue();
    const cid = this.companyContext.currentCompanyId();
    this.service
      .create({
        companyId: cid ?? undefined,
        assetId: val.assetId || undefined,
        purpose: Number(val.purpose) as AssetMovementPurpose,
        transactionDate: val.transactionDate || todayLocalDate(),
        sourceLocationId: val.sourceLocationId || null,
        targetLocationId: val.targetLocationId || null,
        sourceEmployeeId: val.sourceEmployeeId || null,
        targetEmployeeId: val.targetEmployeeId || null,
      } as any)
      .subscribe({
        next: () => {
          this.toaster.success('::SuccessfullySaved');
          this.router.navigate(['/assets/movements']);
        },
        error: (err: any) => {
          this.toaster.error(extractAbpErrorMessage(err, '::SaveFailed'));
          this.isSaving.set(false);
        },
      });
  }
}
