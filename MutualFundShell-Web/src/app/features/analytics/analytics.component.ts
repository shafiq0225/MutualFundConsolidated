import { Component, OnInit } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ToastrService } from 'ngx-toastr';

import { AnalyticsService } from '../../core/services/analytics.service';
import { AuthUserService } from '../../core/services/auth-user.service';
import { AuthCookieService } from '../../core/services/auth-cookie.service';
import {
  AnalyticsHubResponseDto,
  AnalyticsMonthOrderDto,
  MonthlyLedgerYearDto,
  YearSchemeBreakdownDto,
  XirrResponseDto
} from '../../core/models/analytics.model';
import { AuthUserDto } from '../../core/models/auth-user.model';
import { LoadingSpinnerComponent } from '../../shared/components/loading-spinner/loading-spinner.component';

type AnalyticsTab = 'stepup' | 'year' | 'month' | 'h2h' | 'xirr';

const MONTH_LABELS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];

@Component({
  selector: 'app-analytics',
  standalone: true,
  imports: [CommonModule, FormsModule, LoadingSpinnerComponent],
  templateUrl: './analytics.component.html',
  styleUrls: ['./analytics.component.scss']
})
export class AnalyticsComponent implements OnInit {
  loading = true;
  activeTab: AnalyticsTab = 'stepup';

  canSwitchInvestor = false;
  investors: AuthUserDto[] = [];
  selectedInvestorId = 'family';

  data: AnalyticsHubResponseDto | null = null;
  selectedYearForBreakdown: number | 'all' = 0;
  selectedLedgerYear = 0;

  monthLabels = MONTH_LABELS;

  // Month cell drill-down modal
  drillModalOpen = false;
  drillLoading = false;
  drillTitle = '';
  drillOrders: AnalyticsMonthOrderDto[] = [];

  // ── XIRR (money-weighted returns) — live data ────────────────
  xirrData: XirrResponseDto | null = null;
  xirrLoading = false;
  xirrLoaded = false;
  xirrError = false;
  xirrYearsBack: number | null = null;
  readonly xirrPeriods: { label: string; value: number | null }[] = [
    { label: 'Since Inception', value: null },
    { label: 'Last 1 Year', value: 1 },
    { label: 'Last 3 Years', value: 3 },
    { label: 'Last 5 Years', value: 5 }
  ];
  xirrChart: {
    investedPath: string;
    areaPath: string;
    markers: { x: number; y: number }[];
    valueX: number;
    valueY: number;
    valueLabel: string;
    firstLabel: string;
    midLabel: string;
    lastLabel: string;
    yLabels: { y: number; text: string }[];
  } | null = null;
  xirrModalOpen = false;

  constructor(
    private analyticsService: AnalyticsService,
    private authUserService: AuthUserService,
    private authCookie: AuthCookieService,
    private toastr: ToastrService
  ) {}

  ngOnInit(): void {
    const role = this.authCookie.getUser()?.raw['role'];
    this.canSwitchInvestor = role === 'Admin' || role === 'Employee';

    if (this.canSwitchInvestor) {
      this.authUserService.getInvestors().subscribe({
        next: (list) => { this.investors = list ?? []; },
        error: () => { /* non-fatal */ }
      });
    }

    this.loadAnalytics();
  }

  loadAnalytics(): void {
    this.loading = true;
    const filter = this.canSwitchInvestor ? this.selectedInvestorId : null;

    this.analyticsService.getAnalytics(filter).subscribe({
      next: (res) => {
        this.loading = false;
        this.data = res;
        if (res.years.length > 0) {
          const latest = res.years[res.years.length - 1];
          this.selectedYearForBreakdown = latest;
          this.selectedLedgerYear = latest;
        }
      },
      error: (err) => {
        this.loading = false;
        this.toastr.error(err.error?.error || 'Failed to load analytics.');
      }
    });
  }

  onInvestorChange(): void {
    this.loadAnalytics();
    if (this.activeTab === 'xirr') this.loadXirr();
  }

  onXirrPeriodChange(): void {
    this.loadXirr();
  }

  setTab(tab: AnalyticsTab): void {
    this.activeTab = tab;
    if (tab === 'xirr' && !this.xirrLoaded && !this.xirrLoading) {
      this.loadXirr();
    }
  }

  loadXirr(): void {
    this.xirrLoading = true;
    this.xirrError = false;
    const filter = this.canSwitchInvestor ? this.selectedInvestorId : null;

    this.analyticsService.getXirr(filter, this.xirrYearsBack).subscribe({
      next: (res) => {
        this.xirrLoading = false;
        this.xirrLoaded = true;
        this.xirrData = res;
        this.xirrChart = this.buildXirrChart(res);
      },
      error: () => {
        this.xirrLoading = false;
        this.xirrError = true;
        this.toastr.error('Failed to load XIRR analytics.');
      }
    });
  }

  get filteredYearBreakdowns(): YearSchemeBreakdownDto[] {
    if (!this.data) return [];
    if (this.selectedYearForBreakdown === 'all') {
      return [...this.data.yearWise.breakdowns].sort((a, b) => b.year - a.year);
    }
    return this.data.yearWise.breakdowns.filter(b => b.year === this.selectedYearForBreakdown);
  }

  get activeLedgerYear(): MonthlyLedgerYearDto | null {
    if (!this.data || this.data.monthlyLedger.length === 0) return null;
    return this.data.monthlyLedger.find(m => m.year === this.selectedLedgerYear)
      ?? this.data.monthlyLedger[0];
  }

  get stepUpCompareLabel(): string {
    if (!this.data) return '';
    const s = this.data.sipStepUp;
    const base = s.years.length >= 3 ? s.firstYear : s.prevYear;
    const comp = s.years.length >= 3 ? s.prevYear : s.currentYear;
    return `${base}→${comp}`;
  }

  getYearMonths(yr: number): number {
    return this.data?.yearMonthsElapsed?.[yr] ?? 12;
  }

  openMonthOrders(year: number, monthIndex: number, schemeCode: string, schemeName: string): void {
    const monthNum = monthIndex + 1;
    this.drillTitle = `${MONTH_LABELS[monthIndex]} ${year} — ${schemeName}`;
    this.drillModalOpen = true;
    this.drillLoading = true;
    this.drillOrders = [];

    const filter = this.canSwitchInvestor ? this.selectedInvestorId : null;
    this.analyticsService.getMonthOrders(year, monthNum, schemeCode, filter).subscribe({
      next: (orders) => {
        this.drillLoading = false;
        this.drillOrders = orders ?? [];
      },
      error: () => {
        this.drillLoading = false;
        this.toastr.error('Failed to load orders for this month.');
      }
    });
  }

  closeDrillModal(): void {
    this.drillModalOpen = false;
  }

  // ── XIRR helpers ────────────────────────────────────────────
  openXirrModal(): void { this.xirrModalOpen = true; }
  closeXirrModal(): void { this.xirrModalOpen = false; }

  get xirrGap(): number | null {
    const p = this.xirrData?.portfolio;
    if (!p || p.xirrPercent == null) return null;
    return p.simpleReturnPercent - p.xirrPercent;
  }

  xirrGapAbs(simple: number, xirr: number | null | undefined): number | null {
    if (xirr == null) return null;
    return Math.abs(simple - xirr);
  }

  /**
   * Builds a stepped cumulative-invested polyline from the real monthly
   * timeline returned by /api/analytics/xirr (viewBox 900x260).
   */
  private buildXirrChart(res: XirrResponseDto | null): {
    investedPath: string;
    areaPath: string;
    markers: { x: number; y: number }[];
    valueX: number;
    valueY: number;
    valueLabel: string;
    firstLabel: string;
    midLabel: string;
    lastLabel: string;
    yLabels: { y: number; text: string }[];
  } | null {
    const timeline = res?.portfolio?.timeline ?? [];
    const currentValue = res?.portfolio?.currentValue ?? 0;
    if (timeline.length === 0 || currentValue <= 0) return null;

    const x0 = 80, x1 = 800, yBase = 220, yTop = 30;
    const lastCum = timeline[timeline.length - 1].cumulativeInvested;
    const maxVal = Math.max(currentValue, lastCum, 1) * 1.15;
    const toY = (v: number) => yBase - (v / maxVal) * (yBase - yTop);
    const n = timeline.length;
    const toX = (i: number) => (n <= 1 ? (x0 + x1) / 2 : x0 + (i / (n - 1)) * (x1 - x0));

    const pts = timeline.map((p, i) => ({ x: toX(i), y: toY(p.cumulativeInvested) }));

    // Stepped path: horizontal to next x, then vertical to next y (single point draws a flat step)
    let d = n === 1
      ? `M ${x0} ${pts[0].y} L ${pts[0].x} ${pts[0].y}`
      : `M ${pts[0].x} ${pts[0].y}`;
    for (let i = 1; i < pts.length; i++) {
      d += ` L ${pts[i].x} ${pts[i - 1].y} L ${pts[i].x} ${pts[i].y}`;
    }
    const startX = n === 1 ? x0 : pts[0].x;
    const area = d + ` L ${pts[n - 1].x} ${yBase} L ${startX} ${yBase} Z`;

    // Sample ~15 markers max
    const step = Math.max(1, Math.ceil(n / 15));
    const markers = pts.filter((_, i) => i % step === 0 || i === n - 1);

    const valueX = 835;
    const fmt = (v: number) =>
      v >= 100000 ? `₹${(v / 100000).toFixed(1)}L` : `₹${Math.round(v / 1000)}k`;
    const toVal = (y: number) => ((yBase - y) / (yBase - yTop)) * maxVal;
    const yLabels = [40, 100, 160, 220].map(y => ({ y: y + 4, text: fmt(toVal(y)) }));

    return {
      investedPath: d,
      areaPath: area,
      markers,
      valueX,
      valueY: toY(currentValue),
      valueLabel: `₹${(currentValue / 100000).toFixed(1)}L current value`,
      firstLabel: timeline[0].label,
      midLabel: timeline[Math.floor(n / 2)].label,
      lastLabel: timeline[n - 1].label,
      yLabels
    };
  }
}
