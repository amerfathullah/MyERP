import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { Router, RouterModule } from '@angular/router';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { SalesPersonService } from '../../proxy/sales/sales-person.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-sales-person-form',
  standalone: true,
  imports: [CommonModule, RouterModule, ReactiveFormsModule, PageModule, LocalizationPipe, AutoValidationDirective],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::NewSalesPerson' | abpLocalization">
      <form [formGroup]="form" (ngSubmit)="save()">
        <div class="card mb-3"><div class="card-body">
          <div class="row g-3">
            <div class="col-md-4">
              <label class="form-label">{{ '::Name' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="name">
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::CommissionRate' | abpLocalization }} (%)</label>
              <input type="number" class="form-control" formControlName="commissionRate" min="0" max="100" step="0.5">
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::ParentSalesPerson' | abpLocalization }}</label>
              <select class="form-select" formControlName="parentSalesPersonId">
                <option value="">None (root)</option>
                @for (sp of existingPersons; track sp.id) {
                  <option [value]="sp.id">{{ sp.name }}</option>
                }
              </select>
            </div>
            <div class="col-md-2">
              <label class="form-label">{{ '::Type' | abpLocalization }}</label>
              <div class="form-check mt-2">
                <input type="checkbox" class="form-check-input" formControlName="isGroup" id="isGroup">
                <label class="form-check-label" for="isGroup">{{ '::IsGroup' | abpLocalization }}</label>
              </div>
            </div>
          </div>
        </div></div>

        <div class="d-flex gap-2">
          <button type="submit" class="btn btn-primary" [disabled]="!form.valid || saving">
            <i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}
          </button>
          <a class="btn btn-outline-secondary" routerLink="/sales/sales-persons">{{ '::Cancel' | abpLocalization }}</a>
        </div>
      </form>
    </abp-page>
  `
})
export class SalesPersonFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private service = inject(SalesPersonService);
  private router = inject(Router);
  private toaster = inject(ToasterService);

  saving = false;
  existingPersons: any[] = [];

  form = this.fb.group({
    name: ['', Validators.required],
    commissionRate: [0, [Validators.required, Validators.min(0), Validators.max(100)]],
    parentSalesPersonId: [''],
    isGroup: [false]
  });

  ngOnInit() {
    this.service.getTree().subscribe({
      next: res => { this.existingPersons = res ?? []; }
    });
  }

  save() {
    if (!this.form.valid) return;
    this.saving = true;
    const dto = { ...this.form.value };
    if (!dto.parentSalesPersonId) dto.parentSalesPersonId = null;
    this.service.create(dto as any).subscribe({
      next: () => { this.form.markAsPristine(); this.toaster.success('::SuccessfullyCreated'); this.router.navigate(['/sales/sales-persons']); },
      error: (err) => { this.saving = false; this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveSalesPerson')); }
    });
  }

  hasUnsavedChanges(): boolean { return this.form.dirty && !this.saving; }
}
