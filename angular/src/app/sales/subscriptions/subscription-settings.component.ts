import { Component, OnInit, inject, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormBuilder, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { RouterModule } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { LocalizationPipe } from '@abp/ng.core';
import { SubscriptionSettingsService } from '../../proxy/accounting/subscription-settings.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-subscription-settings',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, RouterModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header d-flex justify-content-between align-items-center">
        <h5 class="card-title mb-0">{{ '::SubscriptionSettings' | abpLocalization }}</h5>
        <a routerLink="/sales/subscriptions" class="btn btn-secondary btn-sm">{{ '::BackToSubscriptions' | abpLocalization }}</a>
      </div>
      <div class="card-body">
        <form [formGroup]="form" (ngSubmit)="save()">
          <div class="row">
            <div class="col-md-6 mb-3">
              <label class="form-label">{{ '::GracePeriodDays' | abpLocalization }}</label>
              <input type="number" min="0" class="form-control" formControlName="gracePeriod" placeholder="1">
              <div class="form-text">{{ '::GracePeriodHelp' | abpLocalization }}</div>
            </div>

            <div class="col-md-6 mb-3 d-flex flex-column justify-content-center">
              <div class="form-check form-switch mb-3">
                <input class="form-check-input" type="checkbox" id="cancelAfterGrace" formControlName="cancelAfterGrace">
                <label class="form-check-label fw-semibold" for="cancelAfterGrace">{{ '::CancelSubscriptionAfterGracePeriod' | abpLocalization }}</label>
              </div>

              <div class="form-check form-switch">
                <input class="form-check-input" type="checkbox" id="prorate" formControlName="prorate">
                <label class="form-check-label fw-semibold" for="prorate">{{ '::ProrateChargesForPartialPeriods' | abpLocalization }}</label>
              </div>
            </div>
          </div>

          <button type="submit" class="btn btn-primary mt-3" [disabled]="form.invalid || saving">{{ '::SaveSettings' | abpLocalization }}</button>
        </form>
      </div>
    </div>
  `
})
export class SubscriptionSettingsComponent implements OnInit {
  private fb = inject(FormBuilder);
  private service = inject(SubscriptionSettingsService);
  private toaster = inject(ToasterService);

  form: FormGroup;
  saving = false;

  constructor() {
    this.form = this.fb.group({
      gracePeriod: [1, [Validators.required, Validators.min(0)]],
      cancelAfterGrace: [false],
      prorate: [true],
    });
  }

  ngOnInit() {
    this.service.get().subscribe({
      next: res => {
        this.form.patchValue(res);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  save() {
    if (this.form.invalid || this.saving) return;
    this.saving = true;
    this.service.update(this.form.value).subscribe({
      next: () => {
        this.saving = false;
        this.toaster.success('::SuccessfullySaved');
      },
      error: (err: any) => {
        this.saving = false;
        this.toaster.error(extractAbpErrorMessage(err, '::Failed'));
      },
    });
  }
}
