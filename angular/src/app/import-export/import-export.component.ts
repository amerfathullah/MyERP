import { Component, inject, signal, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { FormsModule, ReactiveFormsModule, FormBuilder, Validators } from '@angular/forms';
import { ToasterService } from '@abp/ng.theme.shared';
import { ImportExportService } from '../proxy/import-export/import-export.service';
import type { ImportJobDto } from '../proxy/import-export/dtos/models';
import { extractAbpErrorMessage } from '../shared/utils/abp-error.util';

@Component({
  selector: 'app-import-export',
  standalone: true,
  imports: [
    CommonModule, PageModule, LocalizationPipe, FormsModule, ReactiveFormsModule],
  templateUrl: './import-export.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./import-export.component.scss'],
})
export class ImportExportComponent implements OnInit {
  private fb = inject(FormBuilder);
  private service = inject(ImportExportService);
  private toaster = inject(ToasterService);

  importForm = this.fb.group({
    entityType: ['Customer', Validators.required],
    file: [null as File | null, Validators.required],
  });

  entityTypes = ['Customer', 'Item'];
  exportEntityType = 'Customer';
  importHistory = signal<ImportJobDto[]>([]);
  isImporting = signal(false);
  isExporting = signal(false);
  refreshingJobId = signal<string | null>(null);

  selectedFileName = '';

  onFileSelected(event: Event): void {
    const input = event.target as HTMLInputElement;
    if (input.files?.length) {
      this.importForm.patchValue({ file: input.files[0] });
      this.selectedFileName = input.files[0].name;
    }
  }

  startImport(): void {
    if (this.importForm.invalid) return;

    const file = this.importForm.get('file')?.value as File;
    const entityType = this.importForm.get('entityType')?.value!;

    this.isImporting.set(true);

    const reader = new FileReader();
    reader.onload = () => {
      const base64 = (reader.result as string).split(',')[1] || btoa(reader.result as string);
      this.service.startImport({
        entityType,
        fileName: file.name,
        fileContent: base64,
      }).subscribe({
        next: (result) => {
          this.isImporting.set(false);
          if (result.status === 2) { // Completed
            this.toaster.success('::ImportCompletedRows', undefined, { messageLocalizationParams: [String(result.successCount)] });
          } else if (result.status === 4) { // PartialSuccess
            this.toaster.warn('::PartialImportSummary', undefined, { messageLocalizationParams: [String(result.successCount), String(result.failureCount)] });
          } else {
            this.toaster.error('::ImportFailedWithDetails', undefined, { messageLocalizationParams: [result.errorDetails ?? ''] });
          }
          this.loadHistory();
        },
        error: (err) => {
          this.isImporting.set(false);
          this.toaster.error(extractAbpErrorMessage(err, '::ImportFailed'));
        },
      });
    };
    reader.readAsDataURL(file);
  }

  exportData(): void {
    this.isExporting.set(true);
    this.service.export({ entityType: this.exportEntityType, format: 0 }).subscribe({
      next: (result) => {
        this.isExporting.set(false);
        // Trigger download
        const byteArray = Uint8Array.from(atob(result.fileContent), c => c.charCodeAt(0));
        const blob = new Blob([byteArray], { type: result.contentType });
        const url = URL.createObjectURL(blob);
        const a = document.createElement('a');
        a.href = url;
        a.download = result.fileName;
        a.click();
        URL.revokeObjectURL(url);
        this.toaster.success('::SuccessfullyExported');
      },
      error: (err) => {
        this.isExporting.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::ExportFailed'));
      },
    });
  }

  loadHistory(): void {
    this.service.getImportHistory({ skipCount: 0, maxResultCount: 10, sorting: '' }).subscribe({
      next: (result) => {
        this.importHistory.set(result.items ?? []);
      },
    });
  }

  refreshJobStatus(jobId: string): void {
    if (!jobId) return;
    this.refreshingJobId.set(jobId);
    this.service.getImportStatus(jobId).subscribe({
      next: (updated) => {
        this.refreshingJobId.set(null);
        this.importHistory.update(list => list.map(j => j.id === jobId ? updated : j));
      },
      error: (err) => {
        this.refreshingJobId.set(null);
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToRefreshStatus'));
      },
    });
  }

  ngOnInit(): void {
    this.loadHistory();
  }

  private l = inject(LocalizationService);

  getStatusLabel(status: number): string {
    const keys: Record<number, string> = { 0: '::Pending', 1: '::Processing', 2: '::Completed', 3: '::Failed', 4: '::Partial' };
    return keys[status] ? this.l.instant(keys[status]) : this.l.instant('::Unknown');
  }

  getStatusColor(status: number): string {
    const map: Record<number, string> = { 0: '', 1: 'accent', 2: 'primary', 3: 'warn', 4: 'warn' };
    return map[status] ?? '';
  }
}
