import { Component, OnInit, inject, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormBuilder, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { Router, ActivatedRoute, RouterModule } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { LocalizationPipe } from '@abp/ng.core';
import { VideoService } from '../../proxy/utilities/video.service';
import { VideoProvider } from '../../proxy/utilities/video-provider.enum';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-video-form',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, RouterModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header">
        <h5 class="card-title mb-0">{{ (isEdit ? '::EditVideo' : '::NewVideo') | abpLocalization }}</h5>
      </div>
      <div class="card-body">
        <form [formGroup]="form" (ngSubmit)="save()">
          <div class="row">
            <div class="col-md-6 mb-3">
              <label class="form-label">{{ '::Title' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="title" [placeholder]="'::Placeholder:VideoTitleExample' | abpLocalization">
            </div>

            <div class="col-md-6 mb-3">
              <label class="form-label">{{ '::Provider' | abpLocalization }} *</label>
              <select class="form-select" formControlName="provider">
                <option [ngValue]="0">{{ '::YouTube' | abpLocalization }}</option>
                <option [ngValue]="1">{{ '::Vimeo' | abpLocalization }}</option>
                <option [ngValue]="2">{{ '::Custom' | abpLocalization }}</option>
              </select>
            </div>
          </div>

          <div class="row">
            <div class="col-md-8 mb-3">
              <label class="form-label">{{ '::VideoUrl' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="url" placeholder="https://www.youtube.com/watch?v=...">
            </div>

            <div class="col-md-4 mb-3">
              <label class="form-label">{{ '::YouTubeVideoId' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="youtubeVideoId" [placeholder]="'::Placeholder:YoutubeVideoIdExample' | abpLocalization">
            </div>
          </div>

          <div class="row">
            <div class="col-md-4 mb-3">
              <label class="form-label">{{ '::PublishDate' | abpLocalization }}</label>
              <input type="date" class="form-control" formControlName="publishDate">
            </div>

            <div class="col-md-4 mb-3">
              <label class="form-label">{{ '::DurationSeconds' | abpLocalization }}</label>
              <input type="number" class="form-control" formControlName="durationSeconds" [placeholder]="'::Placeholder:VideoDurationExample' | abpLocalization">
            </div>

            <div class="col-md-4 mb-3">
              <label class="form-label">{{ '::ThumbnailImageUrl' | abpLocalization }}</label>
              <input type="text" class="form-control" formControlName="imageUrl" placeholder="https://...">
            </div>
          </div>

          <div class="mb-3">
            <label class="form-label">{{ '::Description' | abpLocalization }}</label>
            <textarea class="form-control" rows="3" formControlName="description" [placeholder]="'::Placeholder:VideoNotes' | abpLocalization"></textarea>
          </div>

          <div class="form-check form-switch mb-4">
            <input class="form-check-input" type="checkbox" id="isActive" formControlName="isActive">
            <label class="form-check-label" for="isActive">{{ '::Active' | abpLocalization }}</label>
          </div>

          <div class="d-flex gap-2">
            <button type="submit" class="btn btn-primary" [disabled]="form.invalid">{{ '::Save' | abpLocalization }}</button>
            <a routerLink="/utilities/videos" class="btn btn-secondary">{{ '::Cancel' | abpLocalization }}</a>
          </div>
        </form>
      </div>
    </div>
  `
})
export class VideoFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private service = inject(VideoService);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private toaster = inject(ToasterService);

  form: FormGroup;
  isEdit = false;
  id: string | null = null;

  constructor() {
    this.form = this.fb.group({
      title: ['', [Validators.required, Validators.maxLength(250)]],
      provider: [VideoProvider.YouTube, Validators.required],
      url: ['', [Validators.required, Validators.maxLength(1000), Validators.pattern(/^https?:\/\/[^\s"'<>]+$/i)]],
      youtubeVideoId: ['', Validators.maxLength(100)],
      publishDate: [null],
      durationSeconds: [null],
      description: ['', Validators.maxLength(4000)],
      imageUrl: ['', [Validators.maxLength(1000), Validators.pattern(/^https?:\/\/[^\s"'<>]+$/i)]],
      isActive: [true],
    });
  }

  ngOnInit() {
    this.id = this.route.snapshot.paramMap.get('id');
    if (this.id) {
      this.isEdit = true;
      this.service.get(this.id).subscribe(res => {
        this.form.patchValue({
          title: res.title,
          provider: res.provider,
          url: res.url,
          youtubeVideoId: res.youtubeVideoId,
          publishDate: res.publishDate ? res.publishDate.split('T')[0] : null,
          durationSeconds: res.durationSeconds,
          description: res.description,
          imageUrl: res.imageUrl,
          isActive: res.isActive,
        });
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
        this.router.navigate(['/utilities/videos']);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::Failed')),
    });
  }
}
