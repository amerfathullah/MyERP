import { Component, OnInit, inject, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormBuilder, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { Router, ActivatedRoute, RouterModule } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { LocalizationPipe } from '@abp/ng.core';
import { ShipmentParcelTemplateService } from '../../proxy/inventory/shipment-parcel-template.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-shipment-parcel-template-form',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, RouterModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header">
        <h5 class="card-title mb-0">{{ (isEdit ? '::EditShipmentParcelTemplate' : '::NewShipmentParcelTemplate') | abpLocalization }}</h5>
      </div>
      <div class="card-body">
        <form [formGroup]="form" (ngSubmit)="save()">
          <div class="row mb-3">
            <div class="col-md-8">
              <label class="form-label">{{ '::ParcelTemplateName' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="parcelTemplateName" [placeholder]="'::Placeholder:ParcelTemplateExample' | abpLocalization">
            </div>
            <div class="col-md-4 d-flex align-items-center mt-4">
              <div class="form-check form-switch">
                <input class="form-check-input" type="checkbox" id="isActive" formControlName="isActive">
                <label class="form-check-label" for="isActive">{{ '::Active' | abpLocalization }}</label>
              </div>
            </div>
          </div>

          <div class="row mb-3">
            <div class="col-md-3">
              <label class="form-label">{{ '::LengthCm' | abpLocalization }} *</label>
              <input type="number" step="0.01" class="form-control" formControlName="length" placeholder="0.00">
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::WidthCm' | abpLocalization }} *</label>
              <input type="number" step="0.01" class="form-control" formControlName="width" placeholder="0.00">
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::HeightCm' | abpLocalization }} *</label>
              <input type="number" step="0.01" class="form-control" formControlName="height" placeholder="0.00">
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::WeightKg' | abpLocalization }} *</label>
              <input type="number" step="0.01" class="form-control" formControlName="weight" placeholder="0.00">
            </div>
          </div>

          <div class="mb-3">
            <label class="form-label">{{ '::Description' | abpLocalization }}</label>
            <textarea class="form-control" rows="3" formControlName="description" [placeholder]="'::Placeholder:OptionalPackageSpecifications' | abpLocalization"></textarea>
          </div>

          <div class="d-flex gap-2">
            <button type="submit" class="btn btn-primary" [disabled]="form.invalid">{{ '::Save' | abpLocalization }}</button>
            <a routerLink="/inventory/shipment-parcel-templates" class="btn btn-secondary">{{ '::Cancel' | abpLocalization }}</a>
          </div>
        </form>
      </div>
    </div>
  `
})
export class ShipmentParcelTemplateFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private service = inject(ShipmentParcelTemplateService);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private toaster = inject(ToasterService);

  form: FormGroup;
  isEdit = false;
  id: string | null = null;

  constructor() {
    this.form = this.fb.group({
      parcelTemplateName: ['', [Validators.required, Validators.maxLength(140)]],
      length: [0, [Validators.required, Validators.min(0)]],
      width: [0, [Validators.required, Validators.min(0)]],
      height: [0, [Validators.required, Validators.min(0)]],
      weight: [0, [Validators.required, Validators.min(0)]],
      description: ['', Validators.maxLength(500)],
      isActive: [true],
    });
  }

  ngOnInit() {
    this.id = this.route.snapshot.paramMap.get('id');
    if (this.id) {
      this.isEdit = true;
      this.service.get(this.id).subscribe(res => {
        this.form.patchValue(res);
      });
    }
  }

  save() {
    if (this.form.invalid) return;
    const req = this.isEdit
      ? this.service.update(this.id!, this.form.value)
      : this.service.create(this.form.value);

    req.subscribe({
      next: () => {
        this.toaster.success('::SuccessfullySaved');
        this.router.navigate(['/inventory/shipment-parcel-templates']);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::Failed')),
    });
  }
}
