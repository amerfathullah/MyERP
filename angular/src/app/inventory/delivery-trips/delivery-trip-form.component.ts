import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { FormArray, FormBuilder, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { DeliveryTripService } from '../../proxy/inventory/delivery-trip.service';
import { DeliveryNoteService } from '../../proxy/sales/delivery-note.service';
import type { DeliveryNoteDto } from '../../proxy/sales/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ToasterService } from '@abp/ng.theme.shared';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { nowLocalDateTimeInput } from '../../shared/utils/date-defaults.util';

@Component({
  selector: 'app-delivery-trip-form',
  standalone: true,
  imports: [CommonModule, RouterModule, ReactiveFormsModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header">
        <h5 class="mb-0">
          <i class="bi bi-truck me-2"></i>
          {{ (isEditMode ? 'MyERP::EditDeliveryTrip' : 'MyERP::NewDeliveryTrip') | abpLocalization }}
        </h5>
      </div>
      <div class="card-body">
        <form [formGroup]="form" (ngSubmit)="save()">
          <div class="row mb-3">
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::TripNumber' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="tripNumber" />
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::Driver' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="driver" />
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::Vehicle' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="vehicle" />
            </div>
          </div>

          <div class="row mb-3">
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::DepartureTime' | abpLocalization }} *</label>
              <input type="datetime-local" class="form-control" formControlName="departureTime" />
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::DriverEmail' | abpLocalization }}</label>
              <input type="email" class="form-control" formControlName="driverEmail" />
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::DistanceUom' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="uom" [placeholder]="'::Placeholder:Km' | abpLocalization" />
            </div>
          </div>

          <div class="row mb-3">
            <div class="col-12">
              <label class="form-label">{{ 'MyERP::DriverAddress' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="driverAddress" />
            </div>
          </div>

          <!-- Delivery Stops Section -->
          <div class="d-flex justify-content-between align-items-center border-bottom pb-2 mt-4 mb-3">
            <h6 class="mb-0 text-muted">
              <i class="bi bi-geo-alt me-2"></i>{{ 'MyERP::DeliveryStops' | abpLocalization }}
            </h6>
            <div class="d-flex gap-2">
              <button type="button" class="btn btn-outline-info btn-sm" (click)="toggleDnPicker()">
                <i class="bi bi-box-seam me-1"></i>{{ '::FetchFromDeliveryNotes' | abpLocalization }}
              </button>
              <button type="button" class="btn btn-outline-primary btn-sm" (click)="addStop()">
                <i class="bi bi-plus-lg me-1"></i>{{ 'MyERP::AddStop' | abpLocalization }}
              </button>
            </div>
          </div>

          @if (showDnPicker) {
            <div class="border rounded p-2 mb-3 bg-light">
              <div class="d-flex justify-content-between align-items-center mb-2">
                <strong class="small">{{ '::FetchFromDeliveryNotes' | abpLocalization }}</strong>
                <button type="button" class="btn btn-success btn-sm" (click)="addStopsFromSelectedDns()" [disabled]="selectedDnIds.size === 0 || loadingStops">
                  <i class="bi bi-check-lg me-1"></i>{{ '::AddSelected' | abpLocalization }}
                </button>
              </div>
              <div class="table-responsive" style="max-height: 180px; overflow-y: auto;">
                <table class="table table-sm table-bordered bg-white mb-0">
                  <thead class="table-light">
                    <tr>
                      <th style="width: 36px;"></th>
                      <th>{{ '::DeliveryNote' | abpLocalization }}</th>
                      <th>{{ '::Customer' | abpLocalization }}</th>
                      <th>{{ '::Date' | abpLocalization }}</th>
                    </tr>
                  </thead>
                  <tbody>
                    @for (dn of availableDeliveryNotes; track dn.id) {
                      <tr>
                        <td class="text-center">
                          <input type="checkbox" class="form-check-input" [checked]="selectedDnIds.has(dn.id!)" (change)="toggleDnSelection(dn.id!)" />
                        </td>
                        <td class="font-monospace small">{{ dn.deliveryNumber }}</td>
                        <td class="small">{{ dn.customerName }}</td>
                        <td class="small">{{ dn.postingDate | date:'dd/MM/yyyy' }}</td>
                      </tr>
                    } @empty {
                      <tr><td colspan="4" class="text-center text-muted small py-2">{{ '::NoRecordsFound' | abpLocalization }}</td></tr>
                    }
                  </tbody>
                </table>
              </div>
            </div>
          }

          <div formArrayName="deliveryStops">
            <div class="table-responsive">
              <table class="table table-bordered table-sm align-middle">
                <thead class="table-light">
                  <tr>
                    <th style="width: 50px;">#</th>
                    <th>{{ 'MyERP::Address' | abpLocalization }} *</th>
                    <th>{{ 'MyERP::Customer' | abpLocalization }}</th>
                    <th>{{ 'MyERP::DeliveryNote' | abpLocalization }}</th>
                    <th style="width: 120px;">{{ 'MyERP::Distance' | abpLocalization }}</th>
                    <th style="width: 180px;">{{ 'MyERP::EstimatedArrival' | abpLocalization }}</th>
                    <th style="width: 60px;"></th>
                  </tr>
                </thead>
                <tbody>
                  @for (stop of deliveryStops.controls; track stop) {
                    <tr [formGroupName]="$index">
                      <td class="text-center">{{ $index + 1 }}</td>
                      <td>
                        <input type="text" class="form-control form-control-sm" formControlName="address" />
                      </td>
                      <td>
                        <input type="text" class="form-control form-control-sm" formControlName="customerName" />
                      </td>
                      <td>
                        <input type="text" class="form-control form-control-sm" formControlName="deliveryNoteNumber" />
                      </td>
                      <td>
                        <input type="number" step="0.1" class="form-control form-control-sm" formControlName="distance" />
                      </td>
                      <td>
                        <input type="datetime-local" class="form-control form-control-sm" formControlName="estimatedArrival" />
                      </td>
                      <td class="text-center">
                        <button type="button" class="btn btn-outline-danger btn-sm" (click)="removeStop($index)">
                          <i class="bi bi-trash"></i>
                        </button>
                      </td>
                    </tr>
                  } @empty {
                    <tr>
                      <td colspan="7" class="text-center text-muted py-3">
                        {{ 'MyERP::NoStopsAdded' | abpLocalization }}
                      </td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          </div>

          <div class="d-flex justify-content-end gap-2 mt-4">
            <a [routerLink]="['/inventory/delivery-trips']" class="btn btn-secondary btn-sm">
              {{ 'MyERP::Cancel' | abpLocalization }}
            </a>
            <button type="submit" class="btn btn-primary btn-sm" [disabled]="form.invalid || isSaving">
              @if (isSaving) {
                <span class="spinner-border spinner-border-sm me-1" role="status" aria-hidden="true"></span>
              }
              {{ 'MyERP::Save' | abpLocalization }}
            </button>
          </div>
        </form>
      </div>
    </div>
  `
})
export class DeliveryTripFormComponent implements OnInit {
  private readonly fb = inject(FormBuilder);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private readonly service = inject(DeliveryTripService);
  private readonly deliveryNoteService = inject(DeliveryNoteService);
  private readonly companyContext = inject(CompanyContextService);
  private readonly toaster = inject(ToasterService);

  id?: string;
  isEditMode = false;
  isSaving = false;
  showDnPicker = false;
  loadingStops = false;
  availableDeliveryNotes: DeliveryNoteDto[] = [];
  selectedDnIds = new Set<string>();

  form: FormGroup = this.fb.group({
    companyId: ['', Validators.required],
    tripNumber: ['', Validators.required],
    driver: ['', Validators.required],
    vehicle: ['', Validators.required],
    departureTime: [nowLocalDateTimeInput(), Validators.required],
    driverName: [''],
    driverEmail: [''],
    driverAddress: [''],
    uom: ['Km'],
    deliveryStops: this.fb.array([]),
  });

  get deliveryStops(): FormArray {
    return this.form.get('deliveryStops') as FormArray;
  }

  ngOnInit(): void {
    this.id = this.route.snapshot.params?.['id'] ?? this.route.snapshot.paramMap?.get('id') ?? undefined;
    this.isEditMode = !!this.id;

    // Per ERPNext PR #65468: prefer the source Delivery Note's company over the global switcher company.
    const sourceCompanyId =
      this.route.snapshot.queryParamMap?.get('companyId') ??
      this.route.snapshot.queryParams?.['companyId'] ??
      this.companyContext.selectedCompanyId();
    if (sourceCompanyId) {
      this.form.patchValue({ companyId: sourceCompanyId });
    }

    if (this.isEditMode && this.id) {
      this.service.get(this.id).subscribe((trip) => {
        this.form.patchValue({
          companyId: trip.companyId,
          tripNumber: trip.tripNumber,
          driver: trip.driver,
          driverName: trip.driverName,
          driverEmail: trip.driverEmail,
          driverAddress: trip.driverAddress,
          vehicle: trip.vehicle,
          departureTime: trip.departureTime ? trip.departureTime.substring(0, 16) : '',
          uom: trip.uom || 'Km',
        });

        this.deliveryStops.clear();
        if (trip.deliveryStops) {
          for (const stop of trip.deliveryStops) {
            this.deliveryStops.push(this.fb.group({
              id: [stop.id],
              address: [stop.address, Validators.required],
              customerName: [stop.customerName],
              deliveryNoteNumber: [stop.deliveryNoteNumber],
              distance: [stop.distance],
              estimatedArrival: [stop.estimatedArrival ? stop.estimatedArrival.substring(0, 16) : ''],
            }));
          }
        }
      });
    } else {
      // Per ERPNext PRs #65468 & #65580: auto-load stops when navigated from Delivery Note detail/list
      const singleDnId =
        this.route.snapshot.queryParamMap?.get('deliveryNoteId') ??
        this.route.snapshot.queryParams?.['deliveryNoteId'];
      const multiDnIds =
        this.route.snapshot.queryParamMap?.get('deliveryNoteIds') ??
        this.route.snapshot.queryParams?.['deliveryNoteIds'];
      const preselectedIds: string[] = [];
      if (singleDnId) preselectedIds.push(singleDnId);
      if (typeof multiDnIds === 'string' && multiDnIds.trim()) {
        for (const id of multiDnIds.split(',').map(s => s.trim()).filter(Boolean)) {
          if (!preselectedIds.includes(id)) preselectedIds.push(id);
        }
      }
      if (preselectedIds.length > 0 && sourceCompanyId) {
        for (const id of preselectedIds) this.selectedDnIds.add(id);
        this.addStopsFromSelectedDns();
      } else {
        this.addStop();
      }
    }
  }

  addStop(): void {
    this.deliveryStops.push(this.fb.group({
      id: [null],
      address: ['', Validators.required],
      customerName: [''],
      deliveryNoteNumber: [''],
      distance: [0],
      estimatedArrival: [''],
    }));
  }

  removeStop(index: number): void {
    this.deliveryStops.removeAt(index);
  }

  toggleDnPicker(): void {
    this.showDnPicker = !this.showDnPicker;
    if (this.showDnPicker && this.availableDeliveryNotes.length === 0) {
      const companyId = this.form.get('companyId')?.value || this.companyContext.selectedCompanyId();
      this.deliveryNoteService.getList({
        companyId: companyId || undefined,
        status: 'Submitted',
        skipCount: 0,
        maxResultCount: 100,
      }).subscribe({
        next: res => { this.availableDeliveryNotes = res.items ?? []; },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    }
  }

  toggleDnSelection(id: string): void {
    if (this.selectedDnIds.has(id)) {
      this.selectedDnIds.delete(id);
    } else {
      this.selectedDnIds.add(id);
    }
  }

  addStopsFromSelectedDns(): void {
    const companyId = this.form.get('companyId')?.value || this.companyContext.selectedCompanyId();
    if (!companyId || this.selectedDnIds.size === 0) return;
    this.loadingStops = true;
    this.service.getStopsFromDeliveryNotes({
      companyId,
      deliveryNoteIds: Array.from(this.selectedDnIds),
    }).subscribe({
      next: stops => {
        if (this.deliveryStops.length === 1 && !this.deliveryStops.at(0).get('address')?.value) {
          this.deliveryStops.removeAt(0);
        }
        for (const stop of stops ?? []) {
          this.deliveryStops.push(this.fb.group({
            id: [null],
            address: [stop.address || stop.customerAddress || '', Validators.required],
            customerName: [stop.customerName || ''],
            deliveryNoteNumber: [stop.deliveryNoteNumber || ''],
            distance: [stop.distance ?? 0],
            estimatedArrival: [stop.estimatedArrival ? stop.estimatedArrival.substring(0, 16) : ''],
          }));
        }
        this.loadingStops = false;
        this.showDnPicker = false;
        this.selectedDnIds.clear();
      },
      error: (err: any) => {
        this.loadingStops = false;
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  save(): void {
    if (this.form.invalid) return;

    this.isSaving = true;
    const value = this.form.value;

    const request$ = this.isEditMode && this.id
      ? this.service.update(this.id, value)
      : this.service.create(value);

    request$.subscribe({
      next: () => {
        this.isSaving = false;
        this.toaster.success('MyERP::SuccessfullySaved');
        this.router.navigate(['/inventory/delivery-trips']);
      },
      error: (err) => {
        this.isSaving = false;
        this.toaster.error(extractAbpErrorMessage(err, '::SaveFailed'));
      }
    });
  }
}
