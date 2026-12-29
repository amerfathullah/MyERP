import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { SalaryStructureService, SalaryComponentService } from '../../proxy/human-resources';
import type { SalaryComponentDto } from '../../proxy/human-resources/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-salary-structure-form', standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="(editId ? '::EditSalaryStructure' : '::NewSalaryStructure') | abpLocalization">
      <div class="card"><div class="card-body">
        <div class="row mb-3">
          <div class="col-md-4">
            <label class="form-label">{{ '::Name' | abpLocalization }}</label>
            <input class="form-control" (ngModelChange)="isDirty=true" [(ngModel)]="form.name" [placeholder]="'::Placeholder:SalaryStructureName' | abpLocalization" />
          </div>
          <div class="col-md-3">
            <label class="form-label">{{ '::PayrollFrequency' | abpLocalization }}</label>
            <select class="form-select" (ngModelChange)="isDirty=true" [(ngModel)]="form.payrollFrequency">
              <option value="Monthly">{{ '::Monthly' | abpLocalization }}</option>
              <option value="Bimonthly">{{ '::Bimonthly' | abpLocalization }}</option>
              <option value="Weekly">{{ '::Weekly' | abpLocalization }}</option>
            </select>
          </div>
          <div class="col-md-3">
            <label class="form-label">{{ '::Description' | abpLocalization }}</label>
            <input class="form-control" (ngModelChange)="isDirty=true" [(ngModel)]="form.description" />
          </div>
          <div class="col-md-2 d-flex flex-column justify-content-end gap-1">
            <div class="form-check">
              <input type="checkbox" class="form-check-input" (ngModelChange)="isDirty=true" [(ngModel)]="form.isHourlyBased" id="hourly" />
              <label class="form-check-label" for="hourly">{{ '::HourlyBased' | abpLocalization }}</label>
            </div>
            <div class="form-check">
              <input type="checkbox" class="form-check-input" (ngModelChange)="isDirty=true" [(ngModel)]="form.isActive" id="active" />
              <label class="form-check-label" for="active">{{ '::Active' | abpLocalization }}</label>
            </div>
          </div>
        </div>

        <h6 class="mb-2">{{ '::Components' | abpLocalization }}</h6>
        <div class="table-responsive">
          <table class="table table-sm align-middle">
            <thead>
              <tr>
                <th style="min-width: 200px">{{ '::Component' | abpLocalization }}</th>
                <th style="width: 130px">{{ '::Type' | abpLocalization }}</th>
                <th style="width: 120px">{{ '::Amount' | abpLocalization }}</th>
                <th style="min-width: 150px">{{ '::Formula' | abpLocalization }}</th>
                <th style="min-width: 140px">{{ '::Condition' | abpLocalization }}</th>
                <th class="text-center" style="width: 90px">{{ '::Statistical' | abpLocalization }}</th>
                <th></th>
              </tr>
            </thead>
            <tbody>
              @for (d of form.details; track $index) {
                <tr>
                  <td>
                    @if (components.length > 0) {
                      <select class="form-select form-select-sm mb-1"
                        [(ngModel)]="d.salaryComponentId"
                        (ngModelChange)="onComponentSelected(d, $event)">
                        <option value="">-- {{ '::Select' | abpLocalization }} --</option>
                        @for (c of components; track c.id) {
                          <option [value]="c.id">{{ c.name }} ({{ c.componentType === 1 ? ('::Deduction' | abpLocalization) : ('::Earning' | abpLocalization) }})</option>
                        }
                      </select>
                    }
                    <input class="form-control form-control-sm" (ngModelChange)="isDirty=true" [(ngModel)]="d.componentName" [placeholder]="'::Placeholder:ComponentName' | abpLocalization" />
                  </td>
                  <td>
                    <select class="form-select form-select-sm" (ngModelChange)="isDirty=true" [(ngModel)]="d.componentType">
                      <option [ngValue]="0">{{ '::Earning' | abpLocalization }}</option>
                      <option [ngValue]="1">{{ '::Deduction' | abpLocalization }}</option>
                    </select>
                  </td>
                  <td><input type="number" class="form-control form-control-sm" (ngModelChange)="isDirty=true" [(ngModel)]="d.amount" /></td>
                  <td><input class="form-control form-control-sm" (ngModelChange)="isDirty=true" [(ngModel)]="d.formula" [placeholder]="'::Placeholder:Formula' | abpLocalization" /></td>
                  <td><input class="form-control form-control-sm" (ngModelChange)="isDirty=true" [(ngModel)]="d.condition" placeholder="base > 5000" /></td>
                  <td class="text-center">
                    <input type="checkbox" class="form-check-input" (ngModelChange)="isDirty=true" [(ngModel)]="d.isStatisticalComponent" />
                  </td>
                  <td><button type="button" class="btn btn-sm btn-outline-danger" (click)="removeDetail($index)"><i class="fa fa-trash"></i></button></td>
                </tr>
              }
            </tbody>
          </table>
        </div>
        <button type="button" class="btn btn-sm btn-outline-primary mb-3" (click)="addDetail()">
          <i class="fa fa-plus me-1"></i>{{ '::AddItem' | abpLocalization }}
        </button>

        <div class="d-flex justify-content-end gap-2">
          <a class="btn btn-secondary" routerLink="/hr/salary-structures">{{ '::Cancel' | abpLocalization }}</a>
          <button type="button" class="btn btn-primary" (click)="save()" [disabled]="saving"><i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}</button>
        </div>
      </div></div>
    </abp-page>
  `,
})
export class SalaryStructureFormComponent implements OnInit {
  private salaryStructureService = inject(SalaryStructureService);
  private salaryComponentService = inject(SalaryComponentService, { optional: true });
  private route = inject(ActivatedRoute, { optional: true });
  private router = inject(Router);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);

  editId: string | null = null;
  components: SalaryComponentDto[] = [];
  saving = false;
  isDirty = false;
  form: any = {
    name: '',
    payrollFrequency: 'Monthly',
    isHourlyBased: false,
    isActive: true,
    description: '',
    details: [{ salaryComponentId: '', componentName: 'Basic', componentType: 0, amount: 0, formula: '', condition: '', isStatisticalComponent: false }],
  };

  ngOnInit(): void {
    this.editId = this.route?.snapshot?.paramMap?.get('id') ?? null;
    if (this.salaryComponentService) {
      this.salaryComponentService.getList({ skipCount: 0, maxResultCount: 200 }).subscribe({
        next: r => { this.components = r.items ?? []; },
        error: () => { /* ignore optional dropdown load error */ },
      });
    }
    if (this.editId && typeof this.salaryStructureService.get === 'function') {
      this.salaryStructureService.get(this.editId).subscribe({
        next: ss => {
          this.form = {
            companyId: ss.companyId,
            name: ss.name ?? '',
            payrollFrequency: ss.payrollFrequency ?? 'Monthly',
            isHourlyBased: !!ss.isHourlyBased,
            isActive: ss.isActive !== false,
            description: ss.description ?? '',
            details: (ss.details ?? []).map(d => ({
              salaryComponentId: d.salaryComponentId ?? '',
              componentName: d.componentName ?? '',
              componentType: d.componentType ?? 0,
              amount: d.amount ?? 0,
              formula: d.formula ?? '',
              condition: d.condition ?? '',
              isStatisticalComponent: !!d.isStatisticalComponent,
            })),
          };
          this.isDirty = false;
        },
        error: err => {
          this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        },
      });
    }
  }

  onComponentSelected(detail: any, componentId: string): void {
    this.isDirty = true;
    const comp = this.components.find(c => c.id === componentId);
    if (comp) {
      detail.componentName = comp.name ?? detail.componentName;
      detail.componentType = comp.componentType ?? 0;
    }
  }

  addDetail(): void {
    this.isDirty = true;
    this.form.details.push({
      salaryComponentId: '',
      componentName: '',
      componentType: 0,
      amount: 0,
      formula: '',
      condition: '',
      isStatisticalComponent: false,
    });
  }

  removeDetail(index: number): void {
    this.isDirty = true;
    this.form.details.splice(index, 1);
  }

  save(): void {
    this.saving = true;
    const payload = {
      ...this.form,
      companyId: this.form.companyId || this.companyContext.currentCompanyId() || undefined,
      details: (this.form.details ?? []).map((d: any) => ({
        salaryComponentId: d.salaryComponentId || '00000000-0000-0000-0000-000000000000',
        componentName: d.componentName,
        componentType: d.componentType ?? 0,
        amount: Number(d.amount ?? 0),
        formula: d.formula || null,
        isFormulaBasedAmount: !!(d.formula && String(d.formula).trim().length > 0),
        condition: d.condition || null,
        isStatisticalComponent: !!d.isStatisticalComponent,
      })),
    };
    const req$ = this.editId
      ? this.salaryStructureService.update(this.editId, payload)
      : this.salaryStructureService.create(payload);

    req$.subscribe({
      next: () => { this.isDirty = false; this.router.navigate(['/hr/salary-structures']); },
      error: (err) => {
        this.saving = false;
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveSalaryStructure'));
      }
    });
  }

  hasUnsavedChanges(): boolean { return this.isDirty && !this.saving; }
}