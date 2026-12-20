import { Component, OnInit, inject, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormBuilder, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { Router, ActivatedRoute, RouterModule } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { LocalizationPipe } from '@abp/ng.core';
import { SupplierScorecardVariableService } from '../../proxy/purchasing/supplier-scorecard-variable.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-scorecard-variable-form',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, RouterModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header">
        <h5 class="card-title mb-0">{{ (isEdit ? '::EditSupplierScorecardVariable' : '::NewSupplierScorecardVariable') | abpLocalization }}</h5>
      </div>
      <div class="card-body">
        <form [formGroup]="form" (ngSubmit)="save()">
          <div class="row mb-3">
            <div class="col-md-6">
              <label class="form-label">{{ '::VariableLabel' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="variableLabel" [placeholder]="'::Placeholder:ScorecardVariableLabelExample' | abpLocalization">
            </div>
            <div class="col-md-6">
              <label class="form-label">{{ '::ParameterName' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="paramName" [placeholder]="'::Placeholder:ScorecardParamNameExample' | abpLocalization">
            </div>
          </div>

          <div class="row mb-3">
            <div class="col-md-8">
              <label class="form-label">{{ '::Path' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="path" [placeholder]="'::Placeholder:ScorecardPathExample' | abpLocalization">
            </div>
            <div class="col-md-4 d-flex align-items-end">
              <div class="form-check">
                <input type="checkbox" class="form-check-input" id="isCustom" formControlName="isCustom">
                <label class="form-check-label" for="isCustom">{{ '::CustomVariable' | abpLocalization }}</label>
              </div>
            </div>
          </div>

          <div class="mb-3">
            <label class="form-label">{{ '::Description' | abpLocalization }}</label>
            <textarea class="form-control" rows="3" formControlName="description" [placeholder]="'::Placeholder:OptionalDescription' | abpLocalization"></textarea>
          </div>

          <div class="d-flex gap-2">
            <button type="submit" class="btn btn-primary" [disabled]="form.invalid">{{ '::Save' | abpLocalization }}</button>
            <a routerLink="/purchasing/scorecard-variables" class="btn btn-secondary">{{ '::Cancel' | abpLocalization }}</a>
          </div>
        </form>
      </div>
    </div>
  `
})
export class ScorecardVariableFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private service = inject(SupplierScorecardVariableService);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private toaster = inject(ToasterService);

  form: FormGroup;
  isEdit = false;
  id: string | null = null;

  constructor() {
    this.form = this.fb.group({
      variableLabel: ['', [Validators.required, Validators.maxLength(140)]],
      paramName: ['', [Validators.required, Validators.maxLength(140)]],
      path: ['', [Validators.required, Validators.maxLength(255)]],
      isCustom: [false],
      description: ['', Validators.maxLength(500)],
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
        this.router.navigate(['/purchasing/scorecard-variables']);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::Failed')),
    });
  }
}
