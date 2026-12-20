import { Component, inject, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { Router, RouterModule } from '@angular/router';
import { FormBuilder, FormArray, ReactiveFormsModule, Validators } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { ShippingRuleService } from '../../proxy/sales/shipping-rule.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-shipping-rule-form',
  standalone: true,
  imports: [CommonModule, RouterModule, ReactiveFormsModule, PageModule, LocalizationPipe, AutoValidationDirective],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::NewShippingRule' | abpLocalization">
      <form [formGroup]="form" (ngSubmit)="save()">
        <div class="card mb-3"><div class="card-body">
          <h6 class="card-title">{{ '::RuleDetails' | abpLocalization }}</h6>
          <div class="row g-3">
            <div class="col-md-4">
              <label class="form-label">{{ '::Label' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="label">
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::Type' | abpLocalization }}</label>
              <select class="form-select" formControlName="ruleType">
                <option [ngValue]="0">{{ '::Selling' | abpLocalization }}</option>
                <option [ngValue]="1">{{ '::Buying' | abpLocalization }}</option>
              </select>
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::Mode' | abpLocalization }}</label>
              <select class="form-select" formControlName="calculationMode">
                <option [ngValue]="0">{{ '::Fixed' | abpLocalization }}</option>
                <option [ngValue]="1">{{ '::BasedOnNetTotal' | abpLocalization }}</option>
                <option [ngValue]="2">{{ '::BasedOnNetWeight' | abpLocalization }}</option>
              </select>
            </div>
            <div class="col-md-2">
              <label class="form-label">{{ '::FixedAmount' | abpLocalization }}</label>
              <input type="number" class="form-control" formControlName="fixedAmount" step="0.01">
            </div>
          </div>
        </div></div>

        <div class="card mb-3"><div class="card-body">
          <div class="d-flex justify-content-between align-items-center mb-3">
            <h6 class="card-title mb-0">{{ '::ConditionsForTieredModes' | abpLocalization }}</h6>
            <button type="button" class="btn btn-outline-primary btn-sm" (click)="addCondition()">
              <i class="fa fa-plus me-1"></i>{{ '::AddCondition' | abpLocalization }}
            </button>
          </div>
          @if (conditions.length > 0) {
            <table class="table table-sm">
              <thead><tr><th>{{ '::From' | abpLocalization }}</th><th>{{ '::ToZeroCatchAll' | abpLocalization }}</th><th>{{ '::Amount' | abpLocalization }}</th><th></th></tr></thead>
              <tbody>
                @for (cond of conditions.controls; track $index; let i = $index) {
                  <tr [formGroup]="$any(cond)">
                    <td><input type="number" class="form-control form-control-sm" formControlName="fromValue"></td>
                    <td><input type="number" class="form-control form-control-sm" formControlName="toValue"></td>
                    <td><input type="number" class="form-control form-control-sm" formControlName="shippingAmount" step="0.01"></td>
                    <td><button type="button" class="btn btn-sm btn-outline-danger" (click)="conditions.removeAt(i)"><i class="fa fa-trash"></i></button></td>
                  </tr>
                }
              </tbody>
            </table>
          }
        </div></div>

        <div class="card mb-3"><div class="card-body">
          <h6 class="card-title">{{ '::Countries' | abpLocalization }} {{ '::LeaveEmptyForGlobal' | abpLocalization }}</h6>
          <div class="d-flex gap-2 align-items-center">
            <input type="text" class="form-control form-control-sm" style="max-width:100px" [placeholder]="'::Placeholder:CountryCode' | abpLocalization" #countryInput>
            <button type="button" class="btn btn-outline-primary btn-sm" (click)="addCountry(countryInput)">{{ '::Add' | abpLocalization }}</button>
          </div>
          @if (countries.length > 0) {
            <div class="mt-2 d-flex gap-1 flex-wrap">
              @for (c of countries; track $index; let i = $index) {
                <span class="badge bg-light text-dark">{{ c }} <i class="fa fa-times ms-1 cursor-pointer" (click)="countries.splice(i,1)"></i></span>
              }
            </div>
          }
        </div></div>

        <div class="d-flex gap-2">
          <button type="submit" class="btn btn-primary" [disabled]="!form.valid || saving">
            <i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}
          </button>
          <a class="btn btn-outline-secondary" routerLink="/sales/shipping-rules">{{ '::Cancel' | abpLocalization }}</a>
        </div>
      </form>
    </abp-page>
  `
})
export class ShippingRuleFormComponent {
  private fb = inject(FormBuilder);
  private service = inject(ShippingRuleService);
  private router = inject(Router);
  private toaster = inject(ToasterService);

  saving = false;
  countries: string[] = [];

  form = this.fb.group({
    label: ['', Validators.required],
    companyId: ['' as any],
    accountId: ['' as any, Validators.required],
    ruleType: [0],
    calculationMode: [0],
    fixedAmount: [0],
    conditions: this.fb.array([])
  });

  get conditions() { return this.form.get('conditions') as FormArray; }

  addCondition() {
    this.conditions.push(this.fb.group({
      fromValue: [0, Validators.required],
      toValue: [0],
      shippingAmount: [0, Validators.required]
    }));
  }

  addCountry(input: HTMLInputElement) {
    const val = input.value.trim().toUpperCase();
    if (val && val.length <= 3 && !this.countries.includes(val)) {
      this.countries.push(val);
      input.value = '';
    }
  }

  save() {
    if (!this.form.valid) return;
    this.saving = true;
    const dto = { ...this.form.value, countries: this.countries, isEnabled: true };
    this.service.create(dto as any).subscribe({
      next: () => { this.form.markAsPristine(); this.toaster.success('::SuccessfullyCreated'); this.router.navigate(['/sales/shipping-rules']); },
      error: (err) => { this.saving = false; this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveShippingRule')); }
    });
  }

  hasUnsavedChanges(): boolean { return this.form.dirty && !this.saving; }
}
