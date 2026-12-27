import { Component, inject, OnInit, AfterViewInit, ViewChild, ElementRef, effect, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { Router } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { LhdnDashboardStore } from '../store/lhdn-dashboard.store';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { Chart, ArcElement, BarElement, LineElement, PointElement, CategoryScale, LinearScale, Tooltip, Legend, PieController, BarController, LineController } from 'chart.js';

Chart.register(ArcElement, BarElement, LineElement, PointElement, CategoryScale, LinearScale, Tooltip, Legend, PieController, BarController, LineController);

interface StatCard {
  labelKey: string;
  count: number;
  textClass: string;
  icon: string;
  statusFilter: string;
}

@Component({
  selector: 'app-lhdn-dashboard',
  standalone: true,
  imports: [
    CommonModule,
    PageModule,
    LocalizationPipe],
  templateUrl: './lhdn-dashboard.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./lhdn-dashboard.component.scss'],
})
export class LhdnDashboardComponent implements OnInit, AfterViewInit {
  readonly store = inject(LhdnDashboardStore);
  private router = inject(Router);
  private localization = inject(LocalizationService);
  private companyContext = inject(CompanyContextService, { optional: true });
  private initialized = false;

  @ViewChild('pieCanvas') pieCanvas!: ElementRef<HTMLCanvasElement>;
  @ViewChild('barCanvas') barCanvas!: ElementRef<HTMLCanvasElement>;
  @ViewChild('trendCanvas') trendCanvas!: ElementRef<HTMLCanvasElement>;

  private pieChart?: Chart;
  private barChart?: Chart;
  private trendChart?: Chart;

  get statusCards(): StatCard[] {
    const stats = this.store.salesStats();
    return [
      { labelKey: '::Valid', count: stats.valid, textClass: 'text-success', icon: 'fa-circle-check', statusFilter: 'Valid' },
      { labelKey: '::Invalid', count: stats.invalid, textClass: 'text-danger', icon: 'fa-circle-xmark', statusFilter: 'Invalid' },
      { labelKey: '::Submitted', count: stats.submitted, textClass: 'text-primary', icon: 'fa-clock', statusFilter: 'Pending' },
      { labelKey: '::Cancelled', count: stats.cancelled, textClass: 'text-secondary', icon: 'fa-ban', statusFilter: 'Cancelled' },
      { labelKey: '::Failed', count: stats.failed, textClass: 'text-warning', icon: 'fa-triangle-exclamation', statusFilter: 'Rejected' },
      { labelKey: '::NotSubmitted', count: stats.notSubmitted, textClass: 'text-muted', icon: 'fa-file', statusFilter: 'NotSubmitted' }];
  }

  openStatusReport(statusFilter: string, reportType: 'sales' | 'purchase' = 'sales'): void {
    const queryParams: Record<string, string> = { status: statusFilter };
    if (reportType === 'purchase') {
      queryParams['reportType'] = 'purchase';
    }
    this.router.navigate(['/e-invoice/reports'], { queryParams });
  }

  constructor() {
    // React to store data changes and update charts
    effect(() => {
      const sales = this.store.salesStats();
      if (this.pieChart) {
        this.pieChart.data.datasets[0].data = [sales.valid, sales.invalid, sales.submitted, sales.cancelled, sales.failed];
        this.pieChart.update();
      }
      if (this.barChart) {
        const purchase = this.store.purchaseStats();
        this.barChart.data.datasets[0].data = [sales.valid, sales.invalid, sales.submitted, sales.cancelled, sales.failed];
        this.barChart.data.datasets[1].data = [purchase.valid, purchase.invalid, purchase.submitted, purchase.cancelled, purchase.failed];
        this.barChart.update();
      }
      if (this.trendChart) {
        const trend = this.store.monthlyTrend();
        this.trendChart.data.labels = trend.map((m) => m.month);
        this.trendChart.data.datasets[0].data = trend.map((m) => m.valid);
        this.trendChart.data.datasets[1].data = trend.map((m) => m.invalid);
        this.trendChart.data.datasets[2].data = trend.map((m) => m.submitted);
        this.trendChart.update();
      }
    });

    // Reload LHDN stats & monthly trend whenever the active company changes
    effect(() => {
      const cid = this.companyContext?.currentCompanyId?.() ?? '';
      if (this.initialized) {
        this.store.loadDashboard(cid);
        this.store.loadMonthlyTrend(cid);
      }
    });
  }

  ngOnInit(): void {
    this.companyContext?.load?.();
    this.initialized = true;
    const cid = this.companyContext?.currentCompanyId?.() ?? '';
    this.store.loadDashboard(cid);
    this.store.loadMonthlyTrend(cid);
  }

  ngAfterViewInit(): void {
    this.initPieChart();
    this.initBarChart();
    this.initTrendChart();
  }

  private get statusChartLabels(): string[] {
    return [
      this.localization.instant('::Valid'),
      this.localization.instant('::Invalid'),
      this.localization.instant('::Submitted'),
      this.localization.instant('::Cancelled'),
      this.localization.instant('::Failed'),
    ];
  }

  private initPieChart(): void {
    const ctx = this.pieCanvas?.nativeElement?.getContext('2d');
    if (!ctx) return;
    this.pieChart = new Chart(ctx, {
      type: 'pie',
      data: {
        labels: this.statusChartLabels,
        datasets: [{
          data: [0, 0, 0, 0, 0],
          backgroundColor: ['#16a34a', '#dc2626', '#2563eb', '#6b7280', '#ea580c'],
        }],
      },
      options: { responsive: true, plugins: { legend: { position: 'bottom' } } },
    });
  }

  private initBarChart(): void {
    const ctx = this.barCanvas?.nativeElement?.getContext('2d');
    if (!ctx) return;
    this.barChart = new Chart(ctx, {
      type: 'bar',
      data: {
        labels: this.statusChartLabels,
        datasets: [
          { label: this.localization.instant('::Sales'), data: [0, 0, 0, 0, 0], backgroundColor: '#2563eb' },
          { label: this.localization.instant('::Purchase'), data: [0, 0, 0, 0, 0], backgroundColor: '#7c3aed' }],
      },
      options: { responsive: true, plugins: { legend: { position: 'bottom' } } },
    });
  }

  private initTrendChart(): void {
    const ctx = this.trendCanvas?.nativeElement?.getContext('2d');
    if (!ctx) return;
    this.trendChart = new Chart(ctx, {
      type: 'line',
      data: {
        labels: [],
        datasets: [
          { label: this.localization.instant('::Valid'), data: [], borderColor: '#16a34a', backgroundColor: '#16a34a', tension: 0.3 },
          { label: this.localization.instant('::Invalid'), data: [], borderColor: '#dc2626', backgroundColor: '#dc2626', tension: 0.3 },
          { label: this.localization.instant('::Submitted'), data: [], borderColor: '#2563eb', backgroundColor: '#2563eb', tension: 0.3 }],
      },
      options: { responsive: true, plugins: { legend: { position: 'bottom' } }, scales: { y: { beginAtZero: true } } },
    });
  }
}
