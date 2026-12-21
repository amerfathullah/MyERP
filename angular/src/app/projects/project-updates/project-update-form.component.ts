import { Component, OnInit, inject, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormBuilder, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { Router, ActivatedRoute, RouterModule } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { LocalizationPipe } from '@abp/ng.core';
import { ProjectUpdateService } from '../../proxy/projects/project-update.service';
import { ProjectService } from '../../proxy/projects/project.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

@Component({
  selector: 'app-project-update-form',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, RouterModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header">
        <h5 class="card-title mb-0">{{ (isEdit ? '::EditProjectUpdate' : '::NewProjectUpdate') | abpLocalization }}</h5>
      </div>
      <div class="card-body">
        <form [formGroup]="form" (ngSubmit)="save()">
          <div class="row mb-3">
            <div class="col-md-6">
              <label class="form-label">{{ '::Project' | abpLocalization }} *</label>
              <select class="form-select" formControlName="projectId" (change)="onProjectSelected()">
                <option [ngValue]="null">{{ '::SelectProject' | abpLocalization }}</option>
                @for (p of projectsList; track p.id) {
                  <option [value]="p.id">{{ p.projectNumber }} - {{ p.projectName }}</option>
                }
              </select>
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::Date' | abpLocalization }} *</label>
              <input type="date" class="form-control" formControlName="date">
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::PercentComplete' | abpLocalization }}</label>
              <input type="number" step="0.1" class="form-control" formControlName="percentComplete" placeholder="0 - 100">
            </div>
          </div>

          <div class="mb-3">
            <label class="form-label">{{ '::Summary' | abpLocalization }}</label>
            <input type="text" class="form-control" formControlName="summary" [placeholder]="'::Placeholder:ProgressSummary' | abpLocalization">
          </div>

          <div class="mb-3">
            <label class="form-label">{{ '::NotesAndDetails' | abpLocalization }}</label>
            <textarea class="form-control" rows="5" formControlName="notes" [placeholder]="'::Placeholder:ProjectUpdateNotes' | abpLocalization"></textarea>
          </div>

          <div class="row mb-4">
            <div class="col-md-4">
              <div class="form-check form-switch mt-2">
                <input class="form-check-input" type="checkbox" id="sent" formControlName="sent">
                <label class="form-check-label" for="sent">{{ '::MarkAsSentPublished' | abpLocalization }}</label>
              </div>
            </div>
          </div>

          <div class="d-flex gap-2">
            <button type="submit" class="btn btn-primary" [disabled]="form.invalid">{{ '::Save' | abpLocalization }}</button>
            <a routerLink="/projects/project-updates" class="btn btn-secondary">{{ '::Cancel' | abpLocalization }}</a>
          </div>
        </form>
      </div>
    </div>
  `
})
export class ProjectUpdateFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private service = inject(ProjectUpdateService);
  private projectService = inject(ProjectService);
  private companyContext = inject(CompanyContextService);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private toaster = inject(ToasterService);

  form: FormGroup;
  isEdit = false;
  id: string | null = null;
  projectsList: any[] = [];

  constructor() {
    const today = todayLocalDate();
    this.form = this.fb.group({
      projectId: [null, Validators.required],
      date: [today, Validators.required],
      percentComplete: [0, [Validators.min(0), Validators.max(100)]],
      summary: ['', Validators.maxLength(500)],
      notes: ['', Validators.maxLength(4000)],
      sent: [false],
    });
  }

  ngOnInit() {
    const cid = this.companyContext.currentCompanyId() || '';
    this.projectService.getList({ companyId: cid || undefined, maxResultCount: 1000 } as any).subscribe(res => {
      this.projectsList = (res.items ?? []).filter(
        (p: any) => !cid || !p.companyId || p.companyId === cid
      );
    });

    this.id = this.route.snapshot.paramMap.get('id');
    if (this.id) {
      this.isEdit = true;
      this.service.get(this.id).subscribe(res => {
        const dateStr = res.date ? res.date.substring(0, 10) : '';
        this.form.patchValue({
          ...res,
          date: dateStr,
        });
      });
    }
  }

  onProjectSelected() {
    const projectId = this.form.get('projectId')?.value;
    if (projectId) {
      const selectedProject = this.projectsList.find(p => p.id === projectId);
      if (selectedProject && selectedProject.percentComplete != null) {
        this.form.patchValue({ percentComplete: selectedProject.percentComplete });
      }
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
        this.router.navigate(['/projects/project-updates']);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::Failed')),
    });
  }
}
