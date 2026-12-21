import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormBuilder, FormGroup, Validators } from '@angular/forms';
import { Router, ActivatedRoute } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { ProjectStore } from '../store/project.store';
import { ProjectService } from '../../proxy/projects/project.service';
import { ProjectTemplateService } from '../../proxy/projects/project-template.service';
import { CompanyService } from '../../proxy/core/company.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { CompanyDto } from '../../proxy/core/models';
import type { ProjectTemplateDto } from '../../proxy/projects/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';

@Component({
  selector: 'app-project-form',
  standalone: true,
  imports: [AutoValidationDirective, SaveShortcutDirective, CommonModule, ReactiveFormsModule, PageModule, LocalizationPipe],
  templateUrl: './project-form.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./project-form.component.scss'],
})
export class ProjectFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private store = inject(ProjectStore);
  private service = inject(ProjectService);
  private companyService = inject(CompanyService);
  private companyContext = inject(CompanyContextService);
  private projectTemplateService = inject(ProjectTemplateService);
  private toaster = inject(ToasterService);

  form!: FormGroup;
  companies = signal<CompanyDto[]>([]);
  projectTemplates = signal<ProjectTemplateDto[]>([]);
  isEditMode = false;
  entityId: string | null = null;

  ngOnInit(): void {
    this.entityId = this.route.snapshot.paramMap.get('id');
    this.isEditMode = !!this.entityId;

    this.form = this.fb.group({
      companyId: ['', Validators.required],
      projectName: ['', [Validators.required, Validators.maxLength(200)]],
      description: [''],
      expectedStartDate: [todayLocalDate()],
      expectedEndDate: [''],
      estimatedCost: [0],
      notes: [''],
      projectTemplateId: [''],
    });

    this.companyService.getList({ skipCount: 0, maxResultCount: 100, sorting: '' })
      .subscribe((res) => this.companies.set(res.items ?? []));

    if (this.isEditMode && this.entityId) {
      this.service.get(this.entityId).subscribe({
        next: (p) => {
          this.form.patchValue({
            companyId: p.companyId ?? '',
            projectName: p.projectName ?? '',
            expectedStartDate: p.expectedStartDate ? p.expectedStartDate.substring(0, 10) : '',
            expectedEndDate: p.expectedEndDate ? p.expectedEndDate.substring(0, 10) : '',
            estimatedCost: p.estimatedCost ?? 0,
            notes: p.notes ?? '',
          });
          this.form.markAsPristine();
        },
        error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    } else {
      const cid = this.companyContext.currentCompanyId();
      if (cid) this.form.patchValue({ companyId: cid });

      this.projectTemplateService.getList().subscribe((res) =>
        this.projectTemplates.set((res.items ?? []).filter(t => !t.disabled)));
    }
  }

  save(): void {
    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }
    const raw = this.form.getRawValue();
    const notes = raw.notes || raw.description || null;
    if (this.isEditMode) {
      const updateDto = {
        projectName: raw.projectName,
        expectedStartDate: raw.expectedStartDate || null,
        expectedEndDate: raw.expectedEndDate || null,
        estimatedCost: Number(raw.estimatedCost) || 0,
        notes,
      };
      this.service.update(this.entityId!, updateDto).subscribe({
        next: () => { this.form.markAsPristine(); this.router.navigate(['/projects', this.entityId]); },
        error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveProject')),
      });
    } else {
      const createDto = {
        companyId: raw.companyId,
        projectName: raw.projectName,
        expectedStartDate: raw.expectedStartDate || null,
        expectedEndDate: raw.expectedEndDate || null,
        estimatedCost: Number(raw.estimatedCost) || 0,
        notes,
        projectTemplateId: raw.projectTemplateId || null,
      };
      this.service.create(createDto).subscribe({
        next: () => { this.form.markAsPristine(); this.router.navigate(['/projects']); },
        error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveProject')),
      });
    }
  }

  cancel(): void {
    this.router.navigate(['/projects']);
  }

  hasUnsavedChanges(): boolean { return this.form.dirty; }
}
