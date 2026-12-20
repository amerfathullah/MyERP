import { Component, OnInit, inject, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormBuilder, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { Router, ActivatedRoute, RouterModule } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { LocalizationPipe } from '@abp/ng.core';
import { CodeListService } from '../../proxy/edi/code-list.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-code-list-form',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, RouterModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header">
        <h5 class="card-title mb-0">{{ (isEdit ? '::EditEdiCodeList' : '::NewEdiCodeList') | abpLocalization }}</h5>
      </div>
      <div class="card-body">
        <form [formGroup]="form" (ngSubmit)="save()">
          <div class="row">
            <div class="col-md-6 mb-3">
              <label class="form-label">{{ '::Title' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="title" [placeholder]="'::Placeholder:CodeListTitle' | abpLocalization">
            </div>

            <div class="col-md-6 mb-3">
              <label class="form-label">{{ '::CanonicalUri' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="canonicalUri" placeholder="urn:oasis:names:specification:ubl:schema:xsd:Invoice-2">
            </div>
          </div>

          <div class="row">
            <div class="col-md-6 mb-3">
              <label class="form-label">{{ '::Url' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="url" placeholder="https://...">
            </div>

            <div class="col-md-6 mb-3">
              <label class="form-label">{{ '::DefaultCommonCode' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="defaultCommonCode" [placeholder]="'::Placeholder:FallbackCommonCode' | abpLocalization">
            </div>
          </div>

          <div class="row">
            <div class="col-md-4 mb-3">
              <label class="form-label">{{ '::Version' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="version" [placeholder]="'::Placeholder:CodeListVersion' | abpLocalization">
            </div>

            <div class="col-md-4 mb-3">
              <label class="form-label">{{ '::Publisher' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="publisher" [placeholder]="'::Placeholder:CodeListPublisher' | abpLocalization">
            </div>

            <div class="col-md-4 mb-3">
              <label class="form-label">{{ '::PublisherId' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="publisherId" [placeholder]="'::Placeholder:CodeListPublisherId' | abpLocalization">
            </div>
          </div>

          <div class="mb-3">
            <label class="form-label">{{ '::Description' | abpLocalization }}</label>
            <textarea class="form-control" rows="3" formControlName="description" [placeholder]="'::Placeholder:CodeListDescription' | abpLocalization"></textarea>
          </div>

          <div class="form-check form-switch mb-4">
            <input class="form-check-input" type="checkbox" id="isActive" formControlName="isActive">
            <label class="form-check-label" for="isActive">{{ '::Active' | abpLocalization }}</label>
          </div>

          <div class="d-flex gap-2">
            <button type="submit" class="btn btn-primary" [disabled]="form.invalid">{{ '::Save' | abpLocalization }}</button>
            <a routerLink="/edi/code-lists" class="btn btn-secondary">{{ '::Cancel' | abpLocalization }}</a>
          </div>
        </form>
      </div>
    </div>
  `
})
export class CodeListFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private service = inject(CodeListService);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private toaster = inject(ToasterService);

  form: FormGroup;
  isEdit = false;
  id: string | null = null;

  constructor() {
    this.form = this.fb.group({
      title: ['', [Validators.required, Validators.maxLength(300)]],
      canonicalUri: ['', Validators.maxLength(500)],
      url: ['', Validators.maxLength(1024)],
      defaultCommonCode: ['', Validators.maxLength(300)],
      version: ['', Validators.maxLength(50)],
      publisher: ['', Validators.maxLength(200)],
      publisherId: ['', Validators.maxLength(100)],
      description: ['', Validators.maxLength(2000)],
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
        this.router.navigate(['/edi/code-lists']);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }
}
