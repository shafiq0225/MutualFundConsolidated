import { Component, DestroyRef, OnInit } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToastrService } from 'ngx-toastr';
import { forkJoin, of } from 'rxjs';
import { catchError, map } from 'rxjs/operators';

import { FamilyPortfolioService } from '../../core/services/family-portfolio.service';
import { HoldingsService } from '../../core/services/holdings.service';
import { AuthFamilyService } from '../../core/services/auth-family.service';
import { AuthService } from '../../core/services/auth.service';
import { AnalyticsService } from '../../core/services/analytics.service';
import { XirrResponseDto } from '../../core/models/analytics.model';
import {
  FamilyOverviewDto,
  MemberSummaryDto,
  HoldingCardDto,
  QuickReturnDto,
  PortfolioHistoryPointDto,
  PortfolioHistoryResponseDto,
  AssetSplitItemDto,
  PortfolioAssetSplitResponseDto,
  MarketCapSplitItemDto,
  PortfolioMarketCapSplitResponseDto,
  SchemeBreakdownItemDto,
  PortfolioSchemeBreakdownResponseDto,
  SchemeComparisonSeriesDto,
  PortfolioSchemeComparisonResponseDto
} from '../../core/models/family-portfolio.model';
import { HoldingDto } from '../../core/models/holding.model';
import { AuthFamilyMemberDto } from '../../core/models/auth-family.model';
import { LoadingSpinnerComponent } from '../../shared/components/loading-spinner/loading-spinner.component';

type PeriodKey =
  | 'yesterday'
  | 'thisWeek'
  | 'oneMonth'
  | 'oneYear'
  | 'twoYear'
  | 'threeYear'
  | 'fiveYear'
  | 'tenYear';

export type PeriodScopeTab = 'all' | 'short' | 'long';
type PeriodGroup = 'short' | 'long';

interface PeriodDef {
  key: PeriodKey;
  label: string;
  color: string;
  group: PeriodGroup;
}

const PERIODS: PeriodDef[] = [
  { key: 'yesterday', label: 'Yesterday', color: '#C08A2E', group: 'short' },
  { key: 'thisWeek',  label: 'This Week', color: '#798CE0', group: 'short' },
  { key: 'oneMonth',  label: '1 Month',   color: '#25A695', group: 'short' },
  { key: 'oneYear',   label: '1 Year',    color: '#DF7452', group: 'short' },
  { key: 'twoYear',   label: '2 Years',   color: '#3A96DD', group: 'long'  },
  { key: 'threeYear', label: '3 Years',   color: '#9D79D6', group: 'long'  },
  { key: 'fiveYear',  label: '5 Years',   color: '#D46A92', group: 'long'  },
  { key: 'tenYear',   label: '10 Years',  color: '#78A646', group: 'long'  }
];

interface PeriodPointInput {
  def: PeriodDef;
  hasData: boolean;
  value: number;
  cagr?: number;
  note?: string;
}

interface DonutArc {
  key: PeriodKey;
  dasharray: string;
  dashoffset: number;
  color: string;
  label: string;
  value: string;
  note?: string;
}

interface DonutModel {
  size: number;
  thickness: number;
  cx: number;
  cy: number;
  r: number;
  arcs: DonutArc[];
}

interface LegendItem {
  key: PeriodKey;
  color: string;
  label: string;
  text: string;
  hasData: boolean;
  positive: boolean;
  note?: string;
  cagrText?: string;
}

interface PeriodDonut {
  donut: DonutModel;
  legend: LegendItem[];
  emptyNote?: string;
}

/** A per-scheme aggregated card ready for display. */
interface SchemeCardVm {
  holdingId: number;
  schemeCode: string;
  schemeName: string;
  fundName: string;
  ownerName: string;
  investedAmount: number;
  currentValue: number;
  units: number;
  gain: number;
  gainPercent: number;
  isGain: boolean;
  yesterdayReturn?: QuickReturnDto | null;
  progressiveDailyReturns?: QuickReturnDto[];
  returns: PeriodDonut;
  pnl: PeriodDonut;
}

/** A holding card tagged with its owning investor. */
type OwnedHoldingCard = HoldingCardDto & {
  investorUserId: string;
  investorName: string;
};

interface AnalyseDonutSegment {
  label: string;
  value: number;
  percent: number;
  color: string;
  dasharray: string;
  dashoffset: number;
}

@Component({
  selector: 'app-investor',
  standalone: true,
  imports: [CommonModule, FormsModule, LoadingSpinnerComponent],
  templateUrl: './investor.component.html',
  styleUrls: ['./investor.component.scss', './investor-analyse.scss']
})
export class InvestorComponent implements OnInit {
  loading = true;
  overview: FamilyOverviewDto | null = null;
  relationshipMap = new Map<string, AuthFamilyMemberDto>();

  allHoldings: HoldingDto[] = [];
  allCards: OwnedHoldingCard[] = [];

  periods = PERIODS;
  private _selectedUserId = 'family'; // 'family' = aggregate view, else a userId
  get selectedUserId(): string {
    return this._selectedUserId;
  }
  set selectedUserId(val: string) {
    const changed = this._selectedUserId !== val;
    this._selectedUserId = val;
    if (changed && this.showAnalyseView) {
      this.loadAnalyseData();
    }
  }

  // Cover & Scheme card period tabs
  coverPeriodTab: PeriodScopeTab = 'all';
  schemePeriodTab: PeriodScopeTab = 'all';

  // Cover donuts
  coverReturns: PeriodDonut | null = null;
  coverPnl: PeriodDonut | null = null;

  // Scheme cards for the current selection
  schemeCards: SchemeCardVm[] = [];

  // Detail-view (per-scheme ledger)
  selectedScheme: SchemeCardVm | null = null;
  ledgerRows: HoldingDto[] = [];
  detailFolioFilter = 'all';
  ledgerSortKey: 'date' | 'year' | 'investor' | 'folio' | 'invested' | 'buyNav' | 'units' | 'currentValue' | 'pnl' | 'pct' = 'date';
  ledgerSortDir: 'asc' | 'desc' = 'desc';

  // Snapshot job trigger
  isTriggeringSnapshot = false;

  // Filters
  schemeFilter = 'all';
  sortOption = 'value-desc';
  dateFrom: string | null = null;
  dateTo: string | null = null;

  // View state (synced with ?view=analyse & ?scheme=<code> query params)
  showDetailView = false;
  showAnalyseView = false;
  private routeView: string | null = null;
  private routeSchemeCode: string | null = null;
  private lastLoadedAnalyseScopeKey: string | null = null;
  private pendingReturnScroll: 'grid' | 'top' | null = null;
  private pendingAnalyseScroll: 'top' | 'topbar' | null = null;

  // Portfolio analysis (feature #1: MF Portfolio analysis)
  readonly analyseRanges: ReadonlyArray<'1M' | '3M' | '6M' | '1Y' | 'All'> = ['1M', '3M', '6M', '1Y', 'All'];
  analyseLoading = false;
  analyseError: string | null = null;
  selectedAnalyseRange: '1M' | '3M' | '6M' | '1Y' | 'All' = 'All';
  hasCompleteNavHistory = true;
  visibleHistoryPoints: PortfolioHistoryPointDto[] = [];
  activeHistoryPoint: PortfolioHistoryPointDto | null = null;
  historyChart = {
    currentPath: '',
    currentAreaPath: '',
    investedPath: '',
    crosshairX: 430,
    dotCurrentY: 140,
    dotInvestedY: 140,
    calloutLeftPct: 50,
    axisStartLabel: '',
    axisMidLabel: '',
    axisEndLabel: ''
  };
  private fullHistoryPoints: PortfolioHistoryPointDto[] = [];
  private historyMinV = 0;
  private historyRangeV = 1;
  private historyLoadSeq = 0;

  // Asset split (feature #2)
  assetSplitLoading = false;
  assetSplitError: string | null = null;
  assetSplit: PortfolioAssetSplitResponseDto | null = null;
  assetDonutSegments: AnalyseDonutSegment[] = [];
  hoveredAssetClass: string | null = null;
  pinnedAssetClass: string | null = null;
  private assetSplitLoadSeq = 0;

  // Market cap split (feature #3)
  mcapSplitLoading = false;
  mcapSplitError: string | null = null;
  mcapSplit: PortfolioMarketCapSplitResponseDto | null = null;
  mcapDonutSegments: AnalyseDonutSegment[] = [];
  hoveredMarketCap: string | null = null;
  pinnedMarketCap: string | null = null;
  private mcapSplitLoadSeq = 0;

  // Scheme-wise analysis & Multi-Scheme Compare (feature #4)
  analyseChartMode: 'value' | 'compare' = 'value';
  schemeBreakdownLoading = false;
  schemeBreakdownError: string | null = null;
  schemeBreakdown: PortfolioSchemeBreakdownResponseDto | null = null;
  schemeBreakdownCat: 'all' | 'Equity' | 'Debt' | 'Commodities' | 'Hybrid' = 'all';
  schemeBreakdownSort: 'current-desc' | 'return-desc' | 'pnl-desc' | 'weight-desc' | 'xirr-desc' = 'current-desc';
  private schemeBreakdownLoadSeq = 0;

  // XIRR state (money-weighted annualized return)
  xirrData: XirrResponseDto | null = null;
  analyseXirrData: XirrResponseDto | null = null;
  private xirrCache = new Map<string, XirrResponseDto>();
  private xirrLoadSeq = 0;
  private analyseXirrLoadSeq = 0;

  compareLoading = false;
  compareError: string | null = null;
  compareSchemeCodes: string[] = [];
  compareData: PortfolioSchemeComparisonResponseDto | null = null;
  visibleCompareDates: string[] = [];
  compareScrubIdx = -1;
  compareZeroY: number | null = null;
  compareSeriesRender: Array<{
    schemeCode: string;
    schemeName: string;
    shortName: string;
    color: string;
    path: string;
    endX: number | null;
    endY: number | null;
    scrubY: number | null;
    latestReturnPercent: number;
  }> = [];
  compareChartMeta = {
    crosshairX: 844,
    calloutLeftPct: 68,
    axisStartLabel: '',
    axisMidLabel: '',
    axisEndLabel: ''
  };
  private compareMinPct = 0;
  private compareRangePct = 1;
  private compareVisibleValues: Array<Array<number | null>> = [];
  private compareLoadSeq = 0;

  // Instant hover tooltip & synchronized slice/row highlight state
  hoveredChartId: string | null = null;
  hoveredPeriodKey: PeriodKey | null = null;
  hoveredPeriodHasData = true;
  activeTooltip: { label: string; value: string; color: string; note?: string; x: number; y: number } | null = null;

  onArcHover(event: MouseEvent, arc: DonutArc, chartId?: string): void {
    if (!arc.label || !arc.value) return;
    this.hoveredChartId = chartId ?? null;
    this.hoveredPeriodKey = arc.key;
    this.hoveredPeriodHasData = true;
    this.activeTooltip = {
      label: arc.label,
      value: arc.value,
      color: arc.color,
      note: arc.note,
      x: event.clientX,
      y: event.clientY
    };
  }

  onLegendHover(event: MouseEvent, item: LegendItem, chartId: string): void {
    this.hoveredChartId = chartId;
    this.hoveredPeriodKey = item.key;
    this.hoveredPeriodHasData = item.hasData;
    const note = item.note ?? (item.cagrText ? `CAGR ${item.cagrText.replace(/[()]/g, '')}` : undefined);
    this.activeTooltip = {
      label: item.label,
      value: item.text,
      color: item.color,
      note,
      x: event.clientX,
      y: event.clientY
    };
  }

  onArcLeave(): void {
    this.hoveredChartId = null;
    this.hoveredPeriodKey = null;
    this.hoveredPeriodHasData = true;
    this.activeTooltip = null;
  }

  isArcActive(chartId: string, key: PeriodKey): boolean {
    return this.hoveredChartId === chartId && this.hoveredPeriodKey === key;
  }

  isArcDimmed(chartId: string, key: PeriodKey): boolean {
    return this.hoveredPeriodHasData && this.hoveredChartId === chartId && this.hoveredPeriodKey !== null && this.hoveredPeriodKey !== key;
  }

  setCoverPeriodTab(tab: PeriodScopeTab): void {
    if (this.coverPeriodTab === tab) return;
    this.coverPeriodTab = tab;
    this.onArcLeave();
    this.buildCoverDonuts();
  }

  setSchemePeriodTab(tab: PeriodScopeTab): void {
    if (this.schemePeriodTab === tab) return;
    this.schemePeriodTab = tab;
    this.onArcLeave();
    this.buildSchemeCards();
  }

  constructor(
    private familyService: FamilyPortfolioService,
    private holdingsService: HoldingsService,
    private authFamilyService: AuthFamilyService,
    private analyticsService: AnalyticsService,
    private toastr: ToastrService,
    private router: Router,
    private route: ActivatedRoute,
    private destroyRef: DestroyRef,
    public auth: AuthService
  ) {}

  ngOnInit(): void {
    this.route.queryParamMap
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe(params => {
        const view = params.get('view');
        const scheme = params.get('scheme');
        this.routeView = view ? view.trim().toLowerCase() : null;
        this.routeSchemeCode = scheme ? scheme.trim() : null;
        this.syncViewFromQueryParams();
      });

    this.loadAll();
  }

  // ── Data loading ──────────────────────────────────────────────
  loadAll(forceRefresh = false): void {
    this.loading = true;
    this.xirrCache.clear();
    this.loadXirrForSelection(true);
    const isRegularUser = this.auth.currentUser()?.role === 'User';

    forkJoin({
      overview: this.familyService.getOverview(true, forceRefresh),
      holdings: this.holdingsService.getAll(forceRefresh),
      groups: isRegularUser
        ? of([])
        : this.authFamilyService.getAllGroups().pipe(catchError(() => of([])))
    }).subscribe({
      next: ({ overview, holdings, groups }) => {
        this.overview = overview;
        this.allHoldings = holdings;
        const anyUserId = overview?.members?.[0]?.investorUserId;
        if (!isRegularUser && anyUserId && groups.length > 0) {
          const group = groups.find(g => g.allMembers.some(m => m.userId === anyUserId));
          const map = new Map<string, AuthFamilyMemberDto>();
          (group?.allMembers ?? []).forEach(m => map.set(m.userId, m));
          this.relationshipMap = map;
        }

        const members = overview?.members ?? [];
        if (members.length === 0 || members.every(m => Array.isArray(m.holdings))) {
          this.allCards = members.flatMap(m =>
            (m.holdings ?? []).map(
              h =>
                ({
                  ...h,
                  investorUserId: m.investorUserId,
                  investorName: m.investorName
                }) as OwnedHoldingCard
            )
          );
          this.rebuildView();
          this.loading = false;
          this.syncViewFromQueryParams();
        } else {
          this.loadMemberCards(overview);
        }
      },
      error: () => {
        this.loading = false;
        this.toastr.error('Failed to load family portfolio.');
      }
    });
  }

  /**
   * Fetch each member's holding cards (which carry the per-period
   * returns needed for the donuts) and flatten them into a single
   * owner-tagged list used to build the scheme cards.
   */
  private loadMemberCards(overview: FamilyOverviewDto): void {
    const members = overview.members ?? [];
    if (members.length === 0) {
      this.allCards = [];
      this.rebuildView();
      this.loading = false;
      this.syncViewFromQueryParams();
      return;
    }

    forkJoin(
      members.map(m =>
        this.familyService.getMemberHoldings(m.investorUserId).pipe(
          map(res =>
            (res.holdings ?? []).map(
              h =>
                ({
                  ...h,
                  investorUserId: m.investorUserId,
                  investorName: m.investorName
                }) as OwnedHoldingCard
            )
          ),
          catchError(() => of([] as OwnedHoldingCard[]))
        )
      )
    ).subscribe({
      next: (lists) => {
        this.allCards = lists.reduce((acc, list) => acc.concat(list), []);
        this.rebuildView();
        this.loading = false;
        this.syncViewFromQueryParams();
      },
      error: () => {
        this.allCards = [];
        this.rebuildView();
        this.loading = false;
        this.syncViewFromQueryParams();
      }
    });
  }

  // ── Member selector ───────────────────────────────────────────
  selectMember(userId: string): void {
    this._selectedUserId = userId;
    this.schemeFilter = 'all';
    this.lastLoadedAnalyseScopeKey = null;
    this.loadXirrForSelection();
    this.rebuildView();

    if (this.routeView === 'analyse') {
      if (this.routeSchemeCode) {
        this.router.navigate(['/portfolio'], {
          queryParams: { view: 'analyse' },
          replaceUrl: true
        });
      } else {
        this.syncViewFromQueryParams();
      }
      return;
    }

    if (this.routeSchemeCode || this.showDetailView) {
      this.pendingReturnScroll = 'top';
      this.router.navigate(['/portfolio'], { replaceUrl: true });
    }
  }

  get currentMember(): MemberSummaryDto | null {
    if (this.selectedUserId === 'family' || !this.overview) return null;
    return (
      this.overview.members.find(m => m.investorUserId === this.selectedUserId) ??
      null
    );
  }

  // ── View builders ─────────────────────────────────────────────
  private rebuildView(): void {
    this.buildCoverDonuts();
    this.buildSchemeCards();
  }

  private periodsForTab(tab: PeriodScopeTab): PeriodDef[] {
    if (tab === 'short') return PERIODS.filter(p => p.group === 'short');
    if (tab === 'long') return PERIODS.filter(p => p.group === 'long');
    return PERIODS;
  }

  private formatMonthYear(raw?: string | null): string | undefined {
    const trimmed = (raw || '').trim();
    if (!trimmed) return undefined;
    const parts = trimmed.split(/\s+/);
    if (parts.length === 3 && /^\d{4}$/.test(parts[2])) {
      return `${parts[1]} '${parts[2].slice(-2)}`;
    }
    return trimmed;
  }

  private formatPeriodNote(hasData: boolean, label: string, raw?: string | null): string | undefined {
    const trimmed = (raw || '').trim();
    if (!hasData) {
      const mmmYy = this.formatMonthYear(trimmed);
      return mmmYy ? `Requires ${label} history (held since ${mmmYy})` : `Requires ${label} holding history`;
    }
    if (!trimmed) return undefined;
    if (/^(Includes|Based on|Since Inception)/i.test(trimmed)) {
      return trimmed;
    }
    if (/^\d+\s+of\s+\d+\s+schemes$/i.test(trimmed)) {
      return `Based on ${trimmed}`;
    }
    const mmmYy = this.formatMonthYear(trimmed);
    return mmmYy ? `Since ${mmmYy}` : trimmed;
  }

  private buildPeriodInputs(
    sources: Array<{ source: MemberSummaryDto | HoldingCardDto; weight: number }>,
    activeDefs: PeriodDef[]
  ): { pctItems: PeriodPointInput[]; amtItems: PeriodPointInput[] } {
    const pctItems: PeriodPointInput[] = [];
    const amtItems: PeriodPointInput[] = [];

    activeDefs.forEach(p => {
      let hasAnyPreExisting = false;
      let hasFullPeriodLot = false;
      let totalAmt = 0;
      let totalBase = 0;
      let weightedPct = 0;
      let fallbackWeight = 0;
      let totalNewBase = 0;
      let totalNewGain = 0;
      let weightedCagr = 0;
      let cagrWeight = 0;
      let partialRaw: string | undefined;
      let sinceInceptionRaw: string | undefined;
      let sinceInceptionBase = 0;
      let earliestRaw: string | undefined;
      let earliestTs = Number.POSITIVE_INFINITY;
      let hasInPeriodCashflow = false;

      sources.forEach(({ source, weight: w }) => {
        const r = this.returnOf(source, p.key);
        if (!r) return;
        if (!r.hasData) {
          if (r.actualFromDate) {
            const parsed = Date.parse(r.actualFromDate);
            if (!Number.isNaN(parsed) && parsed < earliestTs) {
              earliestTs = parsed;
              earliestRaw = r.actualFromDate;
            } else if (!earliestRaw) {
              earliestRaw = r.actualFromDate;
            }
          }
          // Lots bought after period start still contribute their in-period P&L and BaseCapital when pre-existing lots exist.
          if ((r.baseCapital ?? 0) > 0) {
            hasInPeriodCashflow = true;
            totalNewBase += r.baseCapital!;
            totalNewGain += r.periodGainAmount;
          }
          return;
        }
        hasAnyPreExisting = true;
        totalAmt += r.periodGainAmount;
        const b = r.baseCapital ?? 0;
        if (b > 0) {
          totalBase += b;
        } else {
          weightedPct += r.returnPercent * w;
          fallbackWeight += w;
        }
        if (r.isPartialPeriod) {
          hasInPeriodCashflow = true;
          const noteTxt = r.actualFromDate ?? '';
          if (/^Since Inception/i.test(noteTxt)) {
            sinceInceptionBase += b;
            if (!sinceInceptionRaw) sinceInceptionRaw = noteTxt;
          } else if (noteTxt && !partialRaw) {
            partialRaw = noteTxt;
          }
        } else {
          hasFullPeriodLot = true;
        }
        if (!r.isPartialPeriod && (r.cagrPercent ?? 0) !== 0 && p.group === 'long') {
          weightedCagr += (r.cagrPercent ?? 0) * (b > 0 ? b : w);
          cagrWeight += b > 0 ? b : w;
        }
      });

      const hasAnyData = hasAnyPreExisting;
      const combinedAmt = hasAnyData ? (totalAmt + totalNewGain) : 0;
      const combinedBase = totalBase + totalNewBase;
      const valPct = !hasAnyData
        ? 0
        : combinedBase > 0
          ? (combinedAmt / combinedBase) * 100
          : (fallbackWeight > 0 ? weightedPct / fallbackWeight : 0);

      const effectiveNewBase = totalNewBase + (hasFullPeriodLot ? sinceInceptionBase : 0);
      if (hasAnyData && !partialRaw) {
        if (!hasFullPeriodLot && sinceInceptionRaw) {
          partialRaw = sinceInceptionRaw;
        } else if (hasInPeriodCashflow && effectiveNewBase > 0) {
          partialRaw = `Includes ₹${Math.round(effectiveNewBase).toLocaleString('en-IN')} invested in period`;
        }
      }

      const note = this.formatPeriodNote(hasAnyData, p.label, hasAnyData ? partialRaw : earliestRaw);
      const cagr = hasAnyData && !hasInPeriodCashflow && cagrWeight > 0 ? weightedCagr / cagrWeight : undefined;

      pctItems.push({ def: p, hasData: hasAnyData, value: valPct, cagr, note });
      amtItems.push({ def: p, hasData: hasAnyData, value: combinedAmt, note });
    });

    return { pctItems, amtItems };
  }

  private buildCoverDonuts(): void {
    if (!this.overview) {
      this.coverReturns = null;
      this.coverPnl = null;
      return;
    }

    const activeDefs = this.periodsForTab(this.coverPeriodTab);
    const sources = this.selectedUserId === 'family'
      ? (this.overview.members ?? []).map(m => ({ source: m as MemberSummaryDto, weight: m.totalInvested }))
      : (this.currentMember ? [{ source: this.currentMember, weight: this.currentMember.totalInvested || 1 }] : []);

    const { pctItems, amtItems } = this.buildPeriodInputs(sources, activeDefs);
    this.coverReturns = this.buildPeriodDonut(pctItems, true, 118, 14, false);
    this.coverPnl = this.buildPeriodDonut(amtItems, false, 118, 14, false);
  }

  private buildSchemeCards(): void {
    const scoped =
      this.selectedUserId === 'family'
        ? this.allCards
        : this.allCards.filter(c => c.investorUserId === this.selectedUserId);

    // Group holdings (one per order) into a single card per scheme.
    const groups = new Map<string, OwnedHoldingCard[]>();
    scoped.forEach(c => {
      const list = groups.get(c.schemeCode);
      if (list) list.push(c);
      else groups.set(c.schemeCode, [c]);
    });

    const activeDefs = this.periodsForTab(this.schemePeriodTab);
    const cards: SchemeCardVm[] = [];
    groups.forEach((list, schemeCode) => {
      const val = this.aggregateValuation(list);
      const invested = val.invested;
      const currentValue = val.currentValue;
      const units = val.units;
      const gain = val.gain;
      const gainPercent = invested > 0 ? (gain / invested) * 100 : 0;

      const owners = Array.from(new Set(list.map(c => c.investorName)));
      const sources = list.map(c => ({ source: c as HoldingCardDto, weight: c.investedAmount }));
      const { pctItems, amtItems } = this.buildPeriodInputs(sources, activeDefs);

      const yesterdayReturn = this.returnOf(list[0], 'yesterday');

      const progressiveRecords: QuickReturnDto[] = [];
      if (list.length > 0 && list[0].progressiveDailyReturns) {
        const nProg = list[0].progressiveDailyReturns.length;
        for (let k = 0; k < nProg; k++) {
          const baseRec = list[0].progressiveDailyReturns[k];
          if (baseRec.isHoliday) {
            progressiveRecords.push({
              ...baseRec,
              periodGainAmount: 0,
              returnPercent: 0,
              isPositive: false,
              isHoliday: true
            });
            continue;
          }
          let totalGain = 0;
          let totalBase = 0;
          let weightedPct = 0;
          let weight = 0;
          list.forEach(c => {
            const rec = c.progressiveDailyReturns?.[k];
            if (rec && !rec.isHoliday) {
              totalGain += rec.periodGainAmount;
              if ((rec.baseCapital ?? 0) > 0) {
                totalBase += rec.baseCapital!;
              } else {
                weightedPct += rec.returnPercent * c.investedAmount;
                weight += c.investedAmount;
              }
            }
          });
          progressiveRecords.push({
            ...baseRec,
            periodGainAmount: Math.round(totalGain * 100) / 100,
            returnPercent: totalBase > 0
              ? Math.round((totalGain / totalBase) * 10000) / 100
              : (weight > 0 ? Math.round((weightedPct / weight) * 100) / 100 : baseRec.returnPercent),
            isPositive: totalGain >= 0
          });
        }
      }

      const resolvedFundName =
        list.find(c => c.fundName && c.fundName.trim().length > 0)?.fundName.trim() ||
        list[0].fundName ||
        '';

      cards.push({
        holdingId: list[0].holdingId,
        schemeCode,
        schemeName: list[0].schemeName,
        fundName: resolvedFundName,
        ownerName: owners.join(', '),
        investedAmount: invested,
        currentValue,
        units,
        gain,
        gainPercent,
        isGain: gain >= 0,
        yesterdayReturn,
        progressiveDailyReturns: progressiveRecords,
        returns: this.buildPeriodDonut(pctItems, true, 70, 8.5, true),
        pnl: this.buildPeriodDonut(amtItems, false, 70, 8.5, true)
      });
    });

    this.schemeCards = cards.sort((a, b) =>
      b.investedAmount - a.investedAmount
    );
  }

  private returnOf(
    source: MemberSummaryDto | HoldingCardDto,
    key: PeriodKey
  ): QuickReturnDto | null | undefined {
    return (source as unknown as Record<PeriodKey, QuickReturnDto | null | undefined>)[key];
  }

  // ── Donut / legend construction ───────────────────────────────
  private buildPeriodDonut(
    items: PeriodPointInput[],
    isPercent: boolean,
    size: number,
    thickness: number,
    isMini = false
  ): PeriodDonut {
    const r = (size - thickness) / 2;
    const cx = size / 2;
    const cy = size / 2;
    const circumference = 2 * Math.PI * r;
    const arcItems = items.filter(it => it.hasData);
    const totalAbs = arcItems.reduce((s, it) => s + Math.abs(it.value), 0) || 1;

    let offset = 0;
    const arcs: DonutArc[] = arcItems.map(it => {
      const len = circumference * (Math.abs(it.value) / totalAbs);
      const formattedVal = isPercent ? this.signedPct(it.value) : this.signedRupee(it.value);
      const cagrNote = !it.note && isPercent && it.cagr !== undefined ? `CAGR ${it.cagr.toFixed(1)}% p.a.` : undefined;
      const arc: DonutArc = {
        key: it.def.key,
        dasharray: `${len} ${circumference - len}`,
        dashoffset: -offset,
        color: it.def.color,
        label: it.def.label,
        value: formattedVal,
        note: it.note ?? cagrNote
      };
      offset += len;
      return arc;
    });

    const legend: LegendItem[] = arcItems.map(it => ({
      key: it.def.key,
      color: it.def.color,
      label: it.def.label,
      hasData: true,
      text: isPercent ? this.signedPct(it.value) : this.signedRupee(it.value),
      positive: it.value >= 0,
      note: it.note,
      cagrText: !it.note && isPercent && it.cagr !== undefined ? `(${it.cagr.toFixed(1)}% p.a.)` : undefined
    }));

    const emptyNote =
      arcItems.length === 0
        ? (items.find(it => !it.hasData && it.note)?.note ?? 'No period data available yet')
        : undefined;

    return { donut: { size, thickness, cx, cy, r, arcs }, legend, emptyNote };
  }

  // ── Formatting helpers (match reference) ──────────────────────
  fmt(n: number): string {
    return Math.round(Math.abs(n)).toLocaleString('en-IN');
  }
  signedPct(n: number): string {
    return (n >= 0 ? '+' : '-') + Math.abs(n).toFixed(2) + '%';
  }
  signedRupee(n: number): string {
    return (n >= 0 ? '+' : '-') + '₹' + this.fmt(n);
  }

  // ── Aggregate stat helpers (cover) ────────────────────────────
  get totalInvested(): number {
    if (this.selectedUserId === 'family') {
      return this.overview?.totalFamilyInvested ?? 0;
    }
    return this.currentMember?.totalInvested ?? 0;
  }
  get currentValue(): number {
    if (this.selectedUserId === 'family') {
      return this.overview?.totalFamilyCurrentValue ?? 0;
    }
    return this.currentMember?.totalCurrentValue ?? 0;
  }
  get totalGain(): number {
    if (this.selectedUserId === 'family') {
      return this.overview?.totalFamilyGain ?? 0;
    }
    return this.currentMember?.totalGain ?? 0;
  }
  get totalGainPercent(): number {
    if (this.selectedUserId === 'family') {
      return this.overview?.totalFamilyGainPercent ?? 0;
    }
    return this.currentMember?.totalGainPercent ?? 0;
  }

  get yesterdayReturnDto(): QuickReturnDto | null | undefined {
    if (this.selectedUserId === 'family') {
      return this.overview?.familyYesterdayReturn;
    }
    return this.currentMember?.yesterday;
  }

  get yesterdayPnl(): number {
    return this.yesterdayReturnDto?.periodGainAmount ?? 0;
  }

  get yesterdayPct(): number {
    return this.yesterdayReturnDto?.returnPercent ?? 0;
  }

  get yesterdayDates(): string {
    const reportDate = this.overview?.reportDate ? new Date(this.overview.reportDate) : new Date();
    const latestStr = reportDate.toLocaleDateString('en-GB', { day: '2-digit', month: 'short' });
    const fromStr = this.yesterdayReturnDto?.actualFromDate ?? '';
    if (!fromStr) return latestStr;
    const fromShort = fromStr.split(' ').slice(0, 2).join(' ');
    return `${latestStr} vs ${fromShort}`;
  }

  yesterdayDatesForMember(m: MemberSummaryDto): string {
    const reportDate = this.overview?.reportDate ? new Date(this.overview.reportDate) : new Date();
    const latestStr = reportDate.toLocaleDateString('en-GB', { day: '2-digit', month: 'short' });
    const fromStr = m.yesterday?.actualFromDate ?? '';
    if (!fromStr) return latestStr;
    const fromShort = fromStr.split(' ').slice(0, 2).join(' ');
    return `${latestStr} vs ${fromShort}`;
  }

  get progressiveDailyReturns(): QuickReturnDto[] {
    if (this.selectedUserId === 'family') {
      return (this.overview as any)?.progressiveDailyReturns ?? [];
    }
    return (this.currentMember as any)?.progressiveDailyReturns ?? [];
  }

  progressiveSummaryText(list?: QuickReturnDto[] | null): string {
    const items = list ?? [];
    const holidays = items.filter(r => r.isHoliday).length;
    const trading = items.length - holidays;
    if (holidays === 0) {
      return `${items.length} active records`;
    }
    const tLabel = trading === 1 ? '1 trading day' : `${trading} trading days`;
    const hLabel = holidays === 1 ? '1 market holiday' : `${holidays} market holidays`;
    return `${tLabel} • ${hLabel}`;
  }

  // ── Investor details helpers ──────────────────────────────────
  relationOf(userId: string): string {
    return this.relationshipMap.get(userId)?.relationshipType ?? '';
  }
  panOf(userId: string): string {
    return this.relationshipMap.get(userId)?.panNumber ?? userId;
  }
  foliosLinkedFor(userId: string): number {
    return new Set(
      this.allHoldings
        .filter(h => h.investorUserId === userId)
        .map(h => h.folioNumber)
    ).size;
  }

  // ── Scheme filter ─────────────────────────────────────────────
  get uniqueSchemes(): string[] {
    return Array.from(new Set(this.schemeCards.map(c => c.schemeName))).sort();
  }

  get filteredSchemes(): SchemeCardVm[] {
    const base =
      this.schemeFilter === 'all'
        ? this.schemeCards
        : this.schemeCards.filter(c => c.schemeName === this.schemeFilter);
    return this.applySort(base);
  }

  // ── XIRR loading & lookup helpers ─────────────────────────────
  private loadXirrForSelection(forceRefresh = false): void {
    const key = this.selectedUserId || 'family';
    if (!forceRefresh && this.xirrCache.has(key)) {
      this.xirrData = this.xirrCache.get(key)!;
      if (!this.dateFrom && !this.dateTo) {
        this.analyseXirrData = this.xirrData;
      }
      return;
    }

    const seq = ++this.xirrLoadSeq;
    this.analyticsService
      .getXirr(key)
      .pipe(catchError(() => of(null)))
      .subscribe(res => {
        if (seq !== this.xirrLoadSeq) return;
        if (res) {
          this.xirrCache.set(key, res);
        }
        if ((this.selectedUserId || 'family') === key) {
          this.xirrData = res;
          if (!this.dateFrom && !this.dateTo) {
            this.analyseXirrData = res;
          }
        }
      });
  }

  private loadAnalyseXirr(): void {
    if (!this.dateFrom && !this.dateTo) {
      const key = this.selectedUserId || 'family';
      if (this.xirrCache.has(key)) {
        this.analyseXirrData = this.xirrCache.get(key)!;
      } else {
        this.analyseXirrData = this.xirrData;
        this.loadXirrForSelection();
      }
      return;
    }

    const seq = ++this.analyseXirrLoadSeq;
    this.analyticsService
      .getXirr(this.selectedUserId || 'family', null, this.dateFrom, this.dateTo)
      .pipe(catchError(() => of(null)))
      .subscribe(res => {
        if (seq !== this.analyseXirrLoadSeq) return;
        this.analyseXirrData = res;
      });
  }

  get coverXirrPercent(): number | null {
    const p = this.xirrData?.portfolio;
    return p?.hasData && p.xirrPercent != null ? p.xirrPercent : null;
  }

  xirrForInvestor(userId: string): number | null {
    const source = this.xirrCache.get('family') ?? this.xirrData;
    const target = (userId || '').trim().toUpperCase();
    const row = source?.investors?.find(i => (i.investorUserId || '').trim().toUpperCase() === target);
    return row?.xirrPercent ?? null;
  }

  xirrForScheme(schemeCode: string, useAnalyseScope = false): number | null {
    const source = useAnalyseScope
      ? (this.dateFrom || this.dateTo ? this.analyseXirrData : (this.analyseXirrData ?? this.xirrData))
      : this.xirrData;
    const target = (schemeCode || '').trim().toUpperCase();
    const row = source?.schemes?.find(s => (s.schemeCode || '').trim().toUpperCase() === target);
    return row?.xirrPercent ?? null;
  }

  get analyseScopeXirrPercent(): number | null {
    if (this.focusedSchemeCode) {
      return this.xirrForScheme(this.focusedSchemeCode, true);
    }
    const source = (this.dateFrom || this.dateTo)
      ? this.analyseXirrData
      : (this.analyseXirrData ?? this.xirrData);
    return source?.portfolio?.hasData && source.portfolio.xirrPercent != null
      ? source.portfolio.xirrPercent
      : null;
  }

  formatSignedPercentXirr(xirr: number | null | undefined): string {
    if (xirr == null || !Number.isFinite(xirr)) return '—';
    return `${xirr >= 0 ? '+' : '-'}${Math.abs(xirr).toFixed(2)}%`;
  }

  private applySort(list: SchemeCardVm[]): SchemeCardVm[] {
    const [key, dir] = this.sortOption.split('-');
    const sign = dir === 'asc' ? 1 : -1;
    const val = (c: SchemeCardVm): number | string => {
      switch (key) {
        case 'value': return c.currentValue;
        case 'invested': return c.investedAmount;
        case 'pnl': return c.gain;
        case 'pct': return c.gainPercent;
        default: return c.schemeName.toLowerCase();
      }
    };
    return [...list].sort((a, b) => {
      const va = val(a);
      const vb = val(b);
      const cmp = typeof va === 'string'
        ? va.localeCompare(vb as string)
        : (va as number) - (vb as number);
      return cmp !== 0 ? cmp * sign : a.schemeName.localeCompare(b.schemeName);
    });
  }

  onSchemeFilterChange(val: string): void {
    this.schemeFilter = val;
    if (this.showAnalyseView) {
      if (val !== 'all' && this.analyseChartMode === 'compare') {
        this.analyseChartMode = 'value';
      }
      const schemeCode =
        val === 'all'
          ? null
          : (this.schemeCards.find(c => c.schemeName === val)?.schemeCode
            ?? this.schemeBreakdown?.schemes?.find(s => s.schemeName === val)?.schemeCode
            ?? null);
      this.lastLoadedAnalyseScopeKey = null;
      this.router.navigate(['/portfolio'], {
        queryParams: schemeCode ? { view: 'analyse', scheme: schemeCode } : { view: 'analyse' },
        replaceUrl: true
      });
      return;
    }
    if (this.showDetailView) {
      if (val === 'all') {
        this.closeSchemeDetail();
      } else {
        const match = this.schemeCards.find(c => c.schemeName === val);
        if (match) {
          this.openSchemeDetail(match);
        }
      }
    }
  }

  // ── Query-param view synchronization ───────────────────────────
  private syncViewFromQueryParams(): void {
    if (this.loading || !this.overview) return;

    // 1. Analyse mode (?view=analyse [&scheme=<code>])
    if (this.routeView === 'analyse') {
      const wasAnalyse = this.showAnalyseView;
      this.showDetailView = false;
      this.selectedScheme = null;
      this.ledgerRows = [];
      this.detailFolioFilter = 'all';

      if (this.routeSchemeCode) {
        const target = this.routeSchemeCode.toUpperCase();
        const card = this.schemeCards.find(c => c.schemeCode.toUpperCase() === target);
        const breakdownMatch = this.schemeBreakdown?.schemes?.find(
          s => s.schemeCode.toUpperCase() === target
        );
        const resolvedName = card?.schemeName ?? breakdownMatch?.schemeName;
        if (resolvedName) {
          this.schemeFilter = resolvedName;
          if (this.analyseChartMode === 'compare') {
            this.analyseChartMode = 'value';
          }
        } else {
          this.schemeFilter = 'all';
        }
      } else {
        this.schemeFilter = 'all';
      }

      this.showAnalyseView = true;
      const scopeKey = this.currentAnalyseScopeKey();
      if (!wasAnalyse || this.lastLoadedAnalyseScopeKey !== scopeKey) {
        this.lastLoadedAnalyseScopeKey = scopeKey;
        this.loadAnalyseData(!wasAnalyse || this.schemeFilter === 'all' || !this.schemeBreakdown);
      }

      const scrollMode = this.pendingAnalyseScroll ?? (!wasAnalyse ? 'top' : null);
      this.pendingAnalyseScroll = null;
      if (scrollMode === 'topbar') {
        this.scrollIntoViewSmooth('.analyse-topbar', 30);
      } else if (scrollMode === 'top') {
        this.scrollIntoViewSmooth('.wrap', 40);
      }
      return;
    }

    // 2. Scheme Detail ledger mode (?scheme=<code>)
    if (this.routeSchemeCode) {
      const target = this.routeSchemeCode.toUpperCase();
      const match = this.schemeCards.find(c => c.schemeCode.toUpperCase() === target);
      if (!match) {
        this.pendingReturnScroll = 'top';
        this.router.navigate(['/portfolio'], { replaceUrl: true });
        return;
      }

      const sameSchemeAlreadyOpen =
        this.showDetailView && this.selectedScheme?.schemeCode.toUpperCase() === target;
      const comingFromAnalyse = this.showAnalyseView;

      this.showAnalyseView = false;
      this.lastLoadedAnalyseScopeKey = null;
      if (comingFromAnalyse) {
        this.schemeFilter = 'all';
      }
      this.applyDetailState(match, !sameSchemeAlreadyOpen);
      return;
    }

    // 3. Portfolio overview & scheme grid (clean /portfolio)
    const wasSubView = this.showDetailView || this.showAnalyseView;
    const returnScroll = this.pendingReturnScroll;
    this.pendingReturnScroll = null;

    if (wasSubView) {
      this.showDetailView = false;
      this.showAnalyseView = false;
      this.selectedScheme = null;
      this.ledgerRows = [];
      this.detailFolioFilter = 'all';
      this.schemeFilter = 'all';
      this.lastLoadedAnalyseScopeKey = null;

      if (returnScroll === 'grid') {
        setTimeout(() => {
          const grid = document.querySelector('.scheme-grid');
          if (grid) {
            grid.scrollIntoView({ block: 'start', behavior: 'auto' });
            const rect = grid.getBoundingClientRect();
            window.scrollTo({ top: window.scrollY + rect.top, behavior: 'auto' });
          }
        }, 50);
      } else {
        setTimeout(() => {
          window.scrollTo({ top: 0, behavior: 'auto' });
        }, 30);
      }
    }
  }

  private currentAnalyseScopeKey(): string {
    return [
      this.selectedUserId || 'family',
      this.schemeFilter || 'all',
      this.dateFrom || '',
      this.dateTo || ''
    ].join('|');
  }

  private scrollIntoViewSmooth(selector: string, delayMs: number): void {
    setTimeout(() => {
      const el = document.querySelector(selector);
      if (el) {
        el.scrollIntoView({ block: 'start', behavior: 'smooth' });
      }
    }, delayMs);
  }

  private applyDetailState(scheme: SchemeCardVm, resetScrollAndFilters: boolean): void {
    this.selectedScheme = scheme;
    this.showDetailView = true;

    if (resetScrollAndFilters) {
      this.detailFolioFilter = 'all';
      this.ledgerSortKey = 'date';
      this.ledgerSortDir = 'desc';
    }

    this.ledgerRows = this.allHoldings.filter(
      h =>
        h.schemeCode === scheme.schemeCode &&
        (this.selectedUserId === 'family' ||
          h.investorUserId === this.selectedUserId)
    );

    if (resetScrollAndFilters) {
      setTimeout(() => {
        const wrap = document.querySelector('.wrap');
        if (wrap) {
          wrap.scrollIntoView({ block: 'start', behavior: 'auto' });
          const rect = wrap.getBoundingClientRect();
          window.scrollTo({ top: window.scrollY + rect.top, behavior: 'auto' });
        } else {
          window.scrollTo({ top: 0, behavior: 'auto' });
        }
      }, 50);
    }
  }

  // ── Scheme card → detail ledger drill-down ────────────────────
  openSchemeDetail(scheme: SchemeCardVm): void {
    this.router.navigate(['/portfolio'], {
      queryParams: { scheme: scheme.schemeCode }
    });
  }

  closeSchemeDetail(): void {
    this.pendingReturnScroll = 'grid';
    this.router.navigate(['/portfolio']);
  }

  private get dateFilteredLedgerRows(): HoldingDto[] {
    let rows = this.ledgerRows;
    if (this.dateFrom) {
      rows = rows.filter(r => r.purchaseDate && r.purchaseDate.slice(0, 10) >= this.dateFrom!);
    }
    if (this.dateTo) {
      rows = rows.filter(r => r.purchaseDate && r.purchaseDate.slice(0, 10) <= this.dateTo!);
    }
    return rows;
  }

  get detailDateFilteredCount(): number {
    return this.dateFilteredLedgerRows.length;
  }

  get detailFolios(): Array<{ folio: string; count: number }> {
    const counts = new Map<string, number>();
    for (const r of this.dateFilteredLedgerRows) {
      const folio = this.normalizeFolio(r.folioNumber) || 'N/A';
      counts.set(folio, (counts.get(folio) ?? 0) + 1);
    }
    return Array.from(counts.entries())
      .map(([folio, count]) => ({ folio, count }))
      .sort((a, b) => a.folio.localeCompare(b.folio));
  }

  get detailHasMultipleInvestors(): boolean {
    if (this.selectedUserId !== 'family') return false;
    const distinct = new Set(
      this.ledgerRows.map(r => (r.investorUserId || r.investorName || '').trim().toUpperCase())
    );
    return distinct.size > 1;
  }

  get detailOwnerNamesLabel(): string {
    const names = Array.from(new Set(this.ledgerRows.map(r => r.investorName).filter(Boolean)));
    if (names.length === 0) return this.selectedScheme?.ownerName ?? '';
    if (names.length === 1) {
      const rel = this.relationOf(this.ledgerRows[0]?.investorUserId || '');
      return rel ? `${names[0]} (${rel})` : names[0];
    }
    return names.join(', ');
  }

  get detailLatestNavInfo(): { nav: number; dateLabel: string | null } | null {
    const source = this.filteredLedgerRows.length > 0 ? this.filteredLedgerRows : this.ledgerRows;
    const withNav = source.find(r => (r.currentNAV || 0) > 0);
    if (!withNav) return null;
    return {
      nav: withNav.currentNAV,
      dateLabel: withNav.lastUpdatedDate ?? null
    };
  }

  get detailHasActiveFilter(): boolean {
    return !!this.dateFrom || !!this.dateTo || this.detailFolioFilter !== 'all';
  }

  get detailActiveFilterLabel(): string {
    const parts: string[] = [];
    if (this.dateFrom || this.dateTo) {
      if (this.dateFrom && this.dateTo) parts.push(`Date: ${this.dateFrom} to ${this.dateTo}`);
      else if (this.dateFrom) parts.push(`From: ${this.dateFrom}`);
      else if (this.dateTo) parts.push(`To: ${this.dateTo}`);
    }
    if (this.detailFolioFilter !== 'all') {
      parts.push(`Folio: ${this.detailFolioFilter}`);
    }
    return parts.join(' • ');
  }

  setDetailFolio(folio: string): void {
    this.detailFolioFilter = folio;
  }

  clearDetailFilters(): void {
    this.detailFolioFilter = 'all';
    this.clearDateRange();
  }

  toggleLedgerSort(
    key: 'date' | 'year' | 'investor' | 'folio' | 'invested' | 'buyNav' | 'units' | 'currentValue' | 'pnl' | 'pct'
  ): void {
    if (this.ledgerSortKey === key) {
      this.ledgerSortDir = this.ledgerSortDir === 'desc' ? 'asc' : 'desc';
    } else {
      this.ledgerSortKey = key;
      this.ledgerSortDir = (key === 'investor' || key === 'folio') ? 'asc' : 'desc';
    }
  }

  get filteredLedgerRows(): HoldingDto[] {
    let rows = this.dateFilteredLedgerRows;
    if (this.detailFolioFilter !== 'all') {
      rows = rows.filter(
        r => (this.normalizeFolio(r.folioNumber) || 'N/A') === this.detailFolioFilter
      );
    }

    const sign = this.ledgerSortDir === 'asc' ? 1 : -1;
    const key = this.ledgerSortKey;
    return [...rows].sort((a, b) => {
      let cmp = 0;
      switch (key) {
        case 'date': {
          const da = a.purchaseDate ? new Date(a.purchaseDate).getTime() : 0;
          const db = b.purchaseDate ? new Date(b.purchaseDate).getTime() : 0;
          cmp = da - db;
          break;
        }
        case 'year':
          cmp = (a.purchaseYear || 0) - (b.purchaseYear || 0);
          break;
        case 'investor':
          cmp = (a.investorName || '').localeCompare(b.investorName || '');
          break;
        case 'folio':
          cmp = (this.normalizeFolio(a.folioNumber) || '').localeCompare(this.normalizeFolio(b.folioNumber) || '');
          break;
        case 'invested':
          cmp = (a.investedAmount || 0) - (b.investedAmount || 0);
          break;
        case 'buyNav':
          cmp = (a.purchaseNAV || 0) - (b.purchaseNAV || 0);
          break;
        case 'units':
          cmp = (a.units || 0) - (b.units || 0);
          break;
        case 'currentValue':
          cmp = (a.currentValue || 0) - (b.currentValue || 0);
          break;
        case 'pnl':
          cmp = (a.profitLoss || 0) - (b.profitLoss || 0);
          break;
        case 'pct':
          cmp = (a.profitLossPercent || 0) - (b.profitLossPercent || 0);
          break;
      }
      if (cmp !== 0) return cmp * sign;
      const da = a.purchaseDate ? new Date(a.purchaseDate).getTime() : 0;
      const db = b.purchaseDate ? new Date(b.purchaseDate).getTime() : 0;
      return db - da;
    });
  }

  get ledgerTotals() {
    const rows = this.filteredLedgerRows;
    const val = this.aggregateValuation(rows);
    const pct = val.invested > 0 ? (val.gain / val.invested) * 100 : 0;
    return {
      invested: val.invested,
      currentValue: val.currentValue,
      units: val.units,
      pnl: val.gain,
      pct
    };
  }

  private normalizeFolio(folio?: string | null): string {
    const compact = (folio || '').trim().replace(/\s+/g, '');
    return compact.endsWith('/0') ? compact.slice(0, -2) : compact;
  }

  /**
   * Computes folio-grouped valuation (sum of units per folio multiplied by CurrentNAV,
   * rounded to 2 decimal places per folio) to match CAMS statement totals cleanly.
   */
  private aggregateValuation(rows: Array<{
    investorUserId?: string;
    schemeCode: string;
    folioNumber?: string | null;
    units: number;
    purchaseNAV: number;
    currentNAV: number;
    investedAmount: number;
    currentValue: number;
  }>): { invested: number; currentValue: number; units: number; gain: number } {
    const r2 = (n: number) => Math.round(n * 100) / 100;
    const invested = r2(rows.reduce((s, r) => s + (r.investedAmount || 0), 0));
    const units = rows.reduce((s, r) => s + (r.units || 0), 0);

    let currentValue = 0;
    const buckets = new Map<string, { nav: number; units: number }>();

    for (const r of rows) {
      const curNav = r.currentNAV || 0;
      if (curNav <= 0) {
        const fallback = r.currentValue > 0 ? r.currentValue : r.investedAmount;
        currentValue += r2(fallback || 0);
        continue;
      }
      if (r.purchaseNAV > 0 && Math.abs(curNav - r.purchaseNAV) < 0.0001) {
        currentValue += r2(r.investedAmount || 0);
        continue;
      }

      const key = [
        (r.investorUserId || '').trim().toUpperCase(),
        (r.schemeCode || '').trim().toUpperCase(),
        this.normalizeFolio(r.folioNumber).toUpperCase(),
        curNav.toFixed(6)
      ].join('|');
      const bucket = buckets.get(key);
      if (bucket) bucket.units += r.units || 0;
      else buckets.set(key, { nav: curNav, units: r.units || 0 });
    }

    buckets.forEach(b => {
      const roundedUnits = Math.round(b.units * 1e6) / 1e6;
      currentValue += r2(roundedUnits * b.nav);
    });

    currentValue = r2(currentValue);
    return { invested, currentValue, units, gain: r2(currentValue - invested) };
  }

  clearDateRange(): void {
    this.dateFrom = null;
    this.dateTo = null;
    if (this.showAnalyseView) {
      this.loadAnalyseData();
    }
  }

  // ── Portfolio Analyse View (MF Portfolio analysis) ─────────────
  get analyseScopeLabel(): string {
    const memberLabel = this.selectedUserId === 'family'
      ? 'All Members'
      : (this.overview?.members?.find(m => m.investorUserId === this.selectedUserId)?.investorName ?? this.selectedUserId);
    const schemeLabel = this.schemeFilter === 'all' ? 'All Schemes' : this.schemeFilter;
    const rangeParts: string[] = [];
    if (this.dateFrom) rangeParts.push(`from ${this.dateFrom}`);
    if (this.dateTo) rangeParts.push(`to ${this.dateTo}`);
    return rangeParts.length > 0
      ? `${memberLabel} • ${schemeLabel} (${rangeParts.join(' ')})`
      : `${memberLabel} • ${schemeLabel}`;
  }

  toggleAnalyseView(): void {
    if (this.showAnalyseView) {
      this.closeAnalyseView();
      return;
    }
    const schemeCode = this.focusedSchemeCode;
    this.pendingAnalyseScroll = 'top';
    this.router.navigate(['/portfolio'], {
      queryParams: schemeCode ? { view: 'analyse', scheme: schemeCode } : { view: 'analyse' }
    });
  }

  closeAnalyseView(): void {
    this.pendingReturnScroll = 'top';
    this.router.navigate(['/portfolio']);
  }

  onAnalyseFiltersChanged(): void {
    if (this.showAnalyseView) {
      this.lastLoadedAnalyseScopeKey = this.currentAnalyseScopeKey();
      this.loadAnalyseData();
    }
  }

  private getAnalyseFilterParams() {
    const selectedSchemeCode =
      this.schemeFilter !== 'all'
        ? (this.schemeCards.find(c => c.schemeName === this.schemeFilter)?.schemeCode ?? null)
        : null;
    return {
      investorUserId: this.selectedUserId,
      schemeCode: selectedSchemeCode,
      fromDate: this.dateFrom,
      toDate: this.dateTo
    };
  }

  loadAnalyseData(includeBreakdown = true): void {
    this.loadPortfolioHistory();
    this.loadAssetSplit();
    this.loadMarketCapSplit();
    if (includeBreakdown) {
      this.loadSchemeBreakdown();
      this.loadAnalyseXirr();
    }
    if (this.analyseChartMode === 'compare') {
      this.loadSchemeComparison();
    }
  }

  get focusedSchemeCode(): string | null {
    if (this.schemeFilter === 'all') return null;
    const byCard = this.schemeCards.find(c => c.schemeName === this.schemeFilter)?.schemeCode;
    if (byCard) return byCard;
    return this.schemeBreakdown?.schemes?.find(s => s.schemeName === this.schemeFilter)?.schemeCode ?? null;
  }

  setAnalyseChartMode(mode: 'value' | 'compare'): void {
    if (this.analyseChartMode === mode) return;
    if (mode === 'compare' && this.schemeFilter !== 'all') {
      this.schemeFilter = 'all';
      this.loadPortfolioHistory();
      this.loadAssetSplit();
      this.loadMarketCapSplit();
    }
    this.analyseChartMode = mode;
    if (mode === 'compare') {
      this.loadSchemeComparison();
    }
  }

  openAnalyseForScheme(scheme: { schemeCode: string; schemeName: string }, event?: Event): void {
    event?.stopPropagation();
    this.analyseChartMode = 'value';
    this.lastLoadedAnalyseScopeKey = null;
    this.pendingAnalyseScroll = 'top';
    this.router.navigate(['/portfolio'], {
      queryParams: { view: 'analyse', scheme: scheme.schemeCode }
    });
  }

  openFocusedSchemeLedger(): void {
    const code = this.focusedSchemeCode;
    const match = this.schemeCards.find(
      c => (code && c.schemeCode === code) || c.schemeName === this.schemeFilter
    );
    if (match) {
      this.openSchemeDetail(match);
    }
  }

  focusSchemeFromAnalyse(item: SchemeBreakdownItemDto): void {
    if (this.focusedSchemeCode === item.schemeCode) {
      this.onSchemeFilterChange('all');
      return;
    }
    this.analyseChartMode = 'value';
    this.lastLoadedAnalyseScopeKey = null;
    this.pendingAnalyseScroll = 'topbar';
    this.router.navigate(['/portfolio'], {
      queryParams: { view: 'analyse', scheme: item.schemeCode },
      replaceUrl: true
    });
  }

  loadSchemeBreakdown(): void {
    const reqId = ++this.schemeBreakdownLoadSeq;
    this.schemeBreakdownLoading = true;
    this.schemeBreakdownError = null;

    this.familyService
      .getPortfolioSchemeBreakdown(this.getAnalyseFilterParams())
      .subscribe({
        next: (res: PortfolioSchemeBreakdownResponseDto) => {
          if (reqId !== this.schemeBreakdownLoadSeq) return;
          this.schemeBreakdownLoading = false;
          this.schemeBreakdown = res;

          const validSet = new Set((res?.schemes ?? []).map(s => s.schemeCode));
          this.compareSchemeCodes = this.compareSchemeCodes.filter(c => validSet.has(c));
          if (this.compareSchemeCodes.length === 0 && (res?.schemes?.length ?? 0) > 0) {
            this.compareSchemeCodes = res.schemes.slice(0, 3).map(s => s.schemeCode);
          }
          if (this.schemeBreakdownCat !== 'all'
              && !(res?.schemes ?? []).some(s => s.assetClass === this.schemeBreakdownCat)) {
            this.schemeBreakdownCat = 'all';
          }
        },
        error: () => {
          if (reqId !== this.schemeBreakdownLoadSeq) return;
          this.schemeBreakdownLoading = false;
          this.schemeBreakdownError = 'Failed to load scheme breakdown.';
          this.schemeBreakdown = null;
        }
      });
  }

  get schemeBreakdownCategories(): Array<{ key: 'all' | 'Equity' | 'Debt' | 'Commodities' | 'Hybrid'; label: string; count: number }> {
    const schemes = this.schemeBreakdown?.schemes ?? [];
    const cats: Array<{ key: 'all' | 'Equity' | 'Debt' | 'Commodities' | 'Hybrid'; label: string; count: number }> = [
      { key: 'all', label: 'All', count: schemes.length }
    ];
    for (const key of ['Equity', 'Debt', 'Commodities', 'Hybrid'] as const) {
      const count = schemes.filter(s => s.assetClass === key).length;
      if (count > 0) {
        cats.push({ key, label: key, count });
      }
    }
    return cats;
  }

  get filteredBreakdownSchemes(): SchemeBreakdownItemDto[] {
    const schemes = this.schemeBreakdown?.schemes ?? [];
    const base = this.schemeBreakdownCat === 'all'
      ? schemes
      : schemes.filter(s => s.assetClass === this.schemeBreakdownCat);

    const [key] = this.schemeBreakdownSort.split('-');
    return [...base].sort((a, b) => {
      if (key === 'xirr') {
        const xa = this.xirrForScheme(a.schemeCode, true);
        const xb = this.xirrForScheme(b.schemeCode, true);
        if (xa == null && xb == null) return b.currentValue - a.currentValue;
        if (xa == null) return 1;
        if (xb == null) return -1;
        return xb !== xa ? xb - xa : b.currentValue - a.currentValue;
      }
      switch (key) {
        case 'return': return b.returnPercent - a.returnPercent;
        case 'pnl': return b.profitLoss - a.profitLoss;
        case 'weight': return b.portfolioWeightPercent - a.portfolioWeightPercent;
        default: return b.currentValue - a.currentValue;
      }
    });
  }

  setSchemeBreakdownCat(cat: 'all' | 'Equity' | 'Debt' | 'Commodities' | 'Hybrid'): void {
    this.schemeBreakdownCat = cat;
  }

  isSchemeCompared(schemeCode: string): boolean {
    return this.compareSchemeCodes.includes(schemeCode);
  }

  toggleCompareScheme(schemeCode: string, event?: Event): void {
    event?.stopPropagation();
    const idx = this.compareSchemeCodes.indexOf(schemeCode);
    if (idx >= 0) {
      if (this.compareSchemeCodes.length <= 1) {
        this.toastr.info('Keep at least one scheme selected for comparison.');
        return;
      }
      this.compareSchemeCodes = this.compareSchemeCodes.filter(c => c !== schemeCode);
    } else {
      if (this.compareSchemeCodes.length >= 4) {
        this.compareSchemeCodes = [...this.compareSchemeCodes.slice(1), schemeCode];
      } else {
        this.compareSchemeCodes = [...this.compareSchemeCodes, schemeCode];
      }
    }

    if (this.schemeFilter !== 'all') {
      this.schemeFilter = 'all';
      this.loadPortfolioHistory();
      this.loadAssetSplit();
      this.loadMarketCapSplit();
    }
    this.analyseChartMode = 'compare';
    this.loadSchemeComparison();
  }

  loadSchemeComparison(): void {
    const reqId = ++this.compareLoadSeq;
    this.compareLoading = true;
    this.compareError = null;

    const p = this.getAnalyseFilterParams();
    this.familyService
      .getPortfolioSchemeComparison({
        investorUserId: p.investorUserId,
        schemeCodes: this.compareSchemeCodes.length > 0 ? this.compareSchemeCodes : null,
        fromDate: p.fromDate,
        toDate: p.toDate
      })
      .subscribe({
        next: (res: PortfolioSchemeComparisonResponseDto) => {
          if (reqId !== this.compareLoadSeq) return;
          this.compareLoading = false;
          this.compareData = res;
          if (res?.series?.length && this.compareSchemeCodes.length === 0) {
            this.compareSchemeCodes = res.series.map(s => s.schemeCode);
          }
          this.applyCompareRange();
        },
        error: () => {
          if (reqId !== this.compareLoadSeq) return;
          this.compareLoading = false;
          this.compareError = 'Failed to load scheme comparison chart.';
          this.compareData = null;
          this.visibleCompareDates = [];
          this.compareSeriesRender = [];
        }
      });
  }

  loadPortfolioHistory(): void {
    const reqId = ++this.historyLoadSeq;
    this.analyseLoading = true;
    this.analyseError = null;

    this.familyService
      .getPortfolioHistory(this.getAnalyseFilterParams())
      .subscribe({
        next: (res: PortfolioHistoryResponseDto) => {
          if (reqId !== this.historyLoadSeq) return;
          this.analyseLoading = false;
          this.fullHistoryPoints = res?.points ?? [];
          this.hasCompleteNavHistory = res?.hasCompleteNavHistory ?? true;
          this.applyAnalyseRange();
        },
        error: () => {
          if (reqId !== this.historyLoadSeq) return;
          this.analyseLoading = false;
          this.analyseError = 'Failed to load portfolio history chart.';
          this.fullHistoryPoints = [];
          this.visibleHistoryPoints = [];
          this.activeHistoryPoint = null;
        }
      });
  }

  loadAssetSplit(): void {
    const reqId = ++this.assetSplitLoadSeq;
    this.assetSplitLoading = true;
    this.assetSplitError = null;
    this.hoveredAssetClass = null;
    this.pinnedAssetClass = null;

    this.familyService
      .getPortfolioAssetSplit(this.getAnalyseFilterParams())
      .subscribe({
        next: (res: PortfolioAssetSplitResponseDto) => {
          if (reqId !== this.assetSplitLoadSeq) return;
          this.assetSplitLoading = false;
          this.assetSplit = res;
          this.assetDonutSegments = this.buildSplitDonutSegments(
            (res?.items ?? []).map(i => ({
              label: i.assetClass,
              value: i.currentValue,
              percent: i.allocationPercent,
              color: i.color
            }))
          );
        },
        error: () => {
          if (reqId !== this.assetSplitLoadSeq) return;
          this.assetSplitLoading = false;
          this.assetSplitError = 'Failed to load asset split breakdown.';
          this.assetSplit = null;
          this.assetDonutSegments = [];
        }
      });
  }

  get activeAssetClass(): string | null {
    return this.hoveredAssetClass ?? this.pinnedAssetClass;
  }

  get assetDonutCenter(): { label: string; value: string; pct: string } {
    const active = this.activeAssetClass;
    if (active && this.assetSplit?.items) {
      const match = this.assetSplit.items.find(i => i.assetClass === active);
      if (match) {
        return {
          label: match.assetClass,
          value: this.formatRupeeWhole(match.currentValue),
          pct: `${match.allocationPercent.toFixed(2)}%`
        };
      }
    }
    return {
      label: 'Total Value',
      value: this.formatRupeeWhole(this.assetSplit?.totalCurrentValue ?? 0),
      pct: ''
    };
  }

  onAssetHover(assetClass: string | null): void {
    this.hoveredAssetClass = assetClass;
  }

  toggleAssetSelection(assetClass: string): void {
    this.pinnedAssetClass = this.pinnedAssetClass === assetClass ? null : assetClass;
  }

  loadMarketCapSplit(): void {
    const reqId = ++this.mcapSplitLoadSeq;
    this.mcapSplitLoading = true;
    this.mcapSplitError = null;
    this.hoveredMarketCap = null;
    this.pinnedMarketCap = null;

    this.familyService
      .getPortfolioMarketCapSplit(this.getAnalyseFilterParams())
      .subscribe({
        next: (res: PortfolioMarketCapSplitResponseDto) => {
          if (reqId !== this.mcapSplitLoadSeq) return;
          this.mcapSplitLoading = false;
          this.mcapSplit = res;
          this.mcapDonutSegments = this.buildSplitDonutSegments(
            (res?.items ?? []).map(i => ({
              label: i.marketCap,
              value: i.estimatedValue,
              percent: i.allocationPercent,
              color: i.color
            }))
          );
        },
        error: () => {
          if (reqId !== this.mcapSplitLoadSeq) return;
          this.mcapSplitLoading = false;
          this.mcapSplitError = 'Failed to load market cap split breakdown.';
          this.mcapSplit = null;
          this.mcapDonutSegments = [];
        }
      });
  }

  get activeMarketCap(): string | null {
    return this.hoveredMarketCap ?? this.pinnedMarketCap;
  }

  get mcapDonutCenter(): { label: string; value: string; pct: string } {
    const active = this.activeMarketCap;
    if (active && this.mcapSplit?.items) {
      const match = this.mcapSplit.items.find(i => i.marketCap === active);
      if (match) {
        return {
          label: match.marketCap,
          value: this.formatRupeeWhole(match.estimatedValue),
          pct: `${match.allocationPercent.toFixed(2)}%`
        };
      }
    }
    return {
      label: 'Equity Base',
      value: this.formatRupeeWhole(this.mcapSplit?.equityTotalCurrentValue ?? 0),
      pct: ''
    };
  }

  onMarketCapHover(marketCap: string | null): void {
    this.hoveredMarketCap = marketCap;
  }

  toggleMarketCapSelection(marketCap: string): void {
    this.pinnedMarketCap = this.pinnedMarketCap === marketCap ? null : marketCap;
  }

  private buildSplitDonutSegments(
    items: Array<{ label: string; value: number; percent: number; color: string }>
  ): AnalyseDonutSegment[] {
    if (!items.length) return [];
    const r = 68;
    const circ = 2 * Math.PI * r;
    const baseGap = items.length > 1 ? 2.5 : 0;
    let offset = 0;

    return items.map(item => {
      const pct = Math.max(0, Math.min(100, item.percent || 0));
      const len = circ * (pct / 100);
      const effectiveGap = len > 4 ? baseGap : 0;
      const arcLen = Math.max(0, len - effectiveGap);
      const seg: AnalyseDonutSegment = {
        label: item.label,
        value: item.value,
        percent: pct,
        color: item.color || '#5C6EA8',
        dasharray: `${arcLen.toFixed(2)} ${(circ - arcLen).toFixed(2)}`,
        dashoffset: Number((-offset).toFixed(2))
      };
      offset += len;
      return seg;
    });
  }

  setAnalyseRange(range: '1M' | '3M' | '6M' | '1Y' | 'All'): void {
    this.selectedAnalyseRange = range;
    if (this.analyseChartMode === 'compare') {
      this.applyCompareRange();
    } else {
      this.applyAnalyseRange();
    }
  }

  private getRangeStartIndex(dates: string[]): number {
    if (!dates.length || this.selectedAnalyseRange === 'All') return 0;
    const endDate = this.parseYmd(dates[dates.length - 1]);
    const monthsBack =
      this.selectedAnalyseRange === '1M' ? 1
        : this.selectedAnalyseRange === '3M' ? 3
          : this.selectedAnalyseRange === '6M' ? 6
            : 12;
    const cutoff = this.subtractMonthsClamped(endDate, monthsBack);
    const idx = dates.findIndex(d => this.parseYmd(d) >= cutoff);
    return idx >= 0 ? idx : Math.max(0, dates.length - 1);
  }

  private applyAnalyseRange(): void {
    const all = this.fullHistoryPoints;
    if (!all.length) {
      this.visibleHistoryPoints = [];
      this.activeHistoryPoint = null;
      return;
    }

    const startIdx = this.getRangeStartIndex(all.map(pt => pt.date));
    this.visibleHistoryPoints = all.slice(startIdx);
    this.buildHistoryGeometry(this.visibleHistoryPoints.length - 1);
  }

  private applyCompareRange(): void {
    const dates = this.compareData?.dates ?? [];
    const series = this.compareData?.series ?? [];
    if (!dates.length || !series.length) {
      this.visibleCompareDates = [];
      this.compareSeriesRender = [];
      this.compareScrubIdx = -1;
      return;
    }

    const startIdx = this.getRangeStartIndex(dates);
    const visDates = dates.slice(startIdx);
    this.visibleCompareDates = visDates;

    const slicedArrays = series.map(s => (s.returnPercents ?? []).slice(startIdx));
    this.compareVisibleValues = slicedArrays;

    let rawMin = Infinity;
    let rawMax = -Infinity;
    for (const arr of slicedArrays) {
      for (const v of arr) {
        if (v !== null && v !== undefined && Number.isFinite(v)) {
          if (v < rawMin) rawMin = v;
          if (v > rawMax) rawMax = v;
        }
      }
    }

    if (!Number.isFinite(rawMin) || !Number.isFinite(rawMax)) {
      rawMin = 0;
      rawMax = 10;
    }

    const span = rawMax - rawMin;
    const pad = Math.max(span * 0.14, 2);
    this.compareMinPct = rawMin - pad;
    const maxPct = rawMax + pad;
    this.compareRangePct = Math.max(1, maxPct - this.compareMinPct);

    const W = 860, padL = 16, padR = 16, padT = 28, padB = 242;
    const n = visDates.length;
    const toX = (i: number) =>
      n <= 1 ? (padL + (W - padR)) / 2 : padL + (i / (n - 1)) * (W - padL - padR);
    const toY = (v: number) =>
      padB - ((v - this.compareMinPct) / this.compareRangePct) * (padB - padT);

    this.compareZeroY =
      this.compareMinPct <= 0 && maxPct >= 0
        ? Number(toY(0).toFixed(1))
        : null;

    this.compareSeriesRender = series.map((s, sIdx) => {
      const vals = slicedArrays[sIdx];
      const parts: string[] = [];
      let started = false;
      let endX: number | null = null;
      let endY: number | null = null;

      for (let i = 0; i < n; i++) {
        const v = vals[i];
        if (v === null || v === undefined || !Number.isFinite(v)) {
          started = false;
          continue;
        }
        const x = Number(toX(i).toFixed(1));
        const y = Number(toY(v).toFixed(1));
        parts.push(started ? `L ${x} ${y}` : `M ${x} ${y}`);
        started = true;
        endX = x;
        endY = y;
      }

      if (parts.length === 1 && endX !== null && endY !== null) {
        parts.push(`L ${(endX + 0.1).toFixed(1)} ${endY}`);
      }

      const shortName = s.schemeName.split(' - ')[0].trim();
      return {
        schemeCode: s.schemeCode,
        schemeName: s.schemeName,
        shortName,
        color: s.color,
        path: parts.join(' '),
        endX,
        endY,
        scrubY: endY,
        latestReturnPercent: s.latestReturnPercent
      };
    });

    if (n === 1) {
      this.compareChartMeta.axisStartLabel = '';
      this.compareChartMeta.axisMidLabel = this.formatShortDateLabel(visDates[0]);
      this.compareChartMeta.axisEndLabel = '';
    } else {
      this.compareChartMeta.axisStartLabel = this.formatAxisLabel(visDates[0]);
      this.compareChartMeta.axisMidLabel = this.formatAxisLabel(visDates[Math.floor((n - 1) / 2)]);
      this.compareChartMeta.axisEndLabel = this.formatAxisLabel(visDates[n - 1]);
    }

    this.updateCompareScrubIndex(n - 1);
  }

  private updateCompareScrubIndex(idx: number): void {
    const n = this.visibleCompareDates.length;
    if (n === 0) return;

    const clamped = Math.min(Math.max(0, idx), n - 1);
    this.compareScrubIdx = clamped;
    const W = 860, padL = 16, padR = 16, padT = 28, padB = 242;
    const cx = n <= 1 ? (padL + (W - padR)) / 2 : padL + (clamped / (n - 1)) * (W - padL - padR);
    const toY = (v: number) =>
      padB - ((v - this.compareMinPct) / this.compareRangePct) * (padB - padT);

    this.compareChartMeta.crosshairX = Number(cx.toFixed(1));
    this.compareChartMeta.calloutLeftPct = Math.max(16, Math.min(74, (cx / W) * 100));

    for (let sIdx = 0; sIdx < this.compareSeriesRender.length; sIdx++) {
      const v = this.compareVisibleValues[sIdx]?.[clamped];
      this.compareSeriesRender[sIdx].scrubY =
        v !== null && v !== undefined && Number.isFinite(v)
          ? Number(toY(v).toFixed(1))
          : null;
    }
  }

  get activeCompareDateLabel(): string {
    if (this.compareScrubIdx < 0 || this.compareScrubIdx >= this.visibleCompareDates.length) {
      return '';
    }
    return this.formatShortDateLabel(this.visibleCompareDates[this.compareScrubIdx]);
  }

  get activeCompareReadouts(): Array<{ shortName: string; color: string; pct: number | null; currentValue: number | null }> {
    const series = this.compareData?.series ?? [];
    const dates = this.compareData?.dates ?? [];
    if (!series.length || !dates.length || this.compareScrubIdx < 0) return [];
    const startOffset = Math.max(0, dates.length - this.visibleCompareDates.length);
    const rawIdx = startOffset + this.compareScrubIdx;

    return series.map((s, idx) => ({
      shortName: this.compareSeriesRender[idx]?.shortName ?? s.schemeName.split(' - ')[0].trim(),
      color: s.color,
      pct: s.returnPercents?.[rawIdx] ?? null,
      currentValue: s.currentValues?.[rawIdx] ?? null
    }));
  }

  formatSignedPercent(pct: number): string {
    const sign = pct >= 0 ? '+' : '';
    return `${sign}${pct.toFixed(2)}%`;
  }

  private buildHistoryGeometry(activeIdx: number): void {
    const pts = this.visibleHistoryPoints;
    const n = pts.length;
    if (n === 0) {
      this.activeHistoryPoint = null;
      return;
    }

    const W = 860, padL = 16, padR = 16, padT = 28, padB = 242;
    let rawMin = Infinity;
    let rawMax = -Infinity;
    for (const pt of pts) {
      if (pt.invested < rawMin) rawMin = pt.invested;
      if (pt.currentValue < rawMin) rawMin = pt.currentValue;
      if (pt.invested > rawMax) rawMax = pt.invested;
      if (pt.currentValue > rawMax) rawMax = pt.currentValue;
    }

    const span = rawMax - rawMin;
    const visualPad = Math.max(span * 0.12, rawMax * 0.015, 100);
    this.historyMinV = Math.max(0, rawMin - visualPad);
    const maxV = rawMax + visualPad * 0.75;
    this.historyRangeV = Math.max(1, maxV - this.historyMinV);

    const toX = (i: number) =>
      n <= 1 ? (padL + (W - padR)) / 2 : padL + (i / (n - 1)) * (W - padL - padR);
    const toY = (v: number) =>
      padB - ((v - this.historyMinV) / this.historyRangeV) * (padB - padT);

    if (n === 1) {
      const yCur = toY(pts[0].currentValue).toFixed(1);
      const yInv = toY(pts[0].invested).toFixed(1);
      this.historyChart.currentPath = `M 280 ${yCur} L 580 ${yCur}`;
      this.historyChart.investedPath = `M 280 ${yInv} L 580 ${yInv}`;
      this.historyChart.currentAreaPath = `M 280 ${yCur} L 580 ${yCur} L 580 ${padB} L 280 ${padB} Z`;
      this.historyChart.axisStartLabel = '';
      this.historyChart.axisMidLabel = this.formatShortDateLabel(pts[0].date);
      this.historyChart.axisEndLabel = '';
    } else {
      const curParts: string[] = [];
      const invParts: string[] = [];
      for (let i = 0; i < n; i++) {
        const pt = pts[i];
        const x = toX(i).toFixed(1);
        const yc = toY(pt.currentValue).toFixed(1);
        const yi = toY(pt.invested).toFixed(1);
        curParts.push(i === 0 ? `M ${x} ${yc}` : `L ${x} ${yc}`);
        if (i === 0) {
          invParts.push(`M ${x} ${yi}`);
        } else {
          const prevY = toY(pts[i - 1].invested).toFixed(1);
          invParts.push(`L ${x} ${prevY} L ${x} ${yi}`);
        }
      }
      const curPath = curParts.join(' ');
      const lastX = toX(n - 1).toFixed(1);
      const firstX = toX(0).toFixed(1);

      this.historyChart.currentPath = curPath;
      this.historyChart.investedPath = invParts.join(' ');
      this.historyChart.currentAreaPath = `${curPath} L ${lastX} ${padB} L ${firstX} ${padB} Z`;
      this.historyChart.axisStartLabel = this.formatAxisLabel(pts[0].date);
      this.historyChart.axisMidLabel = this.formatAxisLabel(pts[Math.floor((n - 1) / 2)].date);
      this.historyChart.axisEndLabel = this.formatAxisLabel(pts[n - 1].date);
    }

    this.updateScrubIndex(Math.min(Math.max(0, activeIdx), n - 1));
  }

  private updateScrubIndex(idx: number): void {
    const pts = this.visibleHistoryPoints;
    const n = pts.length;
    if (n === 0) return;

    const clamped = Math.min(Math.max(0, idx), n - 1);
    const pt = pts[clamped];
    const W = 860, padL = 16, padR = 16, padT = 28, padB = 242;
    const cx = n <= 1 ? (padL + (W - padR)) / 2 : padL + (clamped / (n - 1)) * (W - padL - padR);
    const toY = (v: number) =>
      padB - ((v - this.historyMinV) / this.historyRangeV) * (padB - padT);

    this.historyChart.crosshairX = Number(cx.toFixed(1));
    this.historyChart.dotCurrentY = Number(toY(pt.currentValue).toFixed(1));
    this.historyChart.dotInvestedY = Number(toY(pt.invested).toFixed(1));
    this.historyChart.calloutLeftPct = Math.max(14, Math.min(74, (cx / W) * 100));
    this.activeHistoryPoint = pt;
  }

  onHistoryMouseMove(event: MouseEvent, svgEl: Element): void {
    this.scrubByClientX(event.clientX, svgEl);
  }

  onHistoryTouchMove(event: TouchEvent, svgEl: Element): void {
    if (event.touches && event.touches.length > 0) {
      this.scrubByClientX(event.touches[0].clientX, svgEl);
    }
  }

  onHistoryPointerLeave(): void {
    if (this.analyseChartMode === 'compare') {
      if (this.visibleCompareDates.length > 0) {
        this.updateCompareScrubIndex(this.visibleCompareDates.length - 1);
      }
      return;
    }
    if (this.visibleHistoryPoints.length > 0) {
      this.updateScrubIndex(this.visibleHistoryPoints.length - 1);
    }
  }

  private scrubByClientX(clientX: number, svgEl: Element): void {
    const n = this.analyseChartMode === 'compare'
      ? this.visibleCompareDates.length
      : this.visibleHistoryPoints.length;
    if (n <= 1) return;
    const rect = svgEl.getBoundingClientRect();
    if (rect.width <= 0) return;
    const rel = Math.max(0, Math.min(1, (clientX - rect.left) / rect.width));
    const idx = Math.round(rel * (n - 1));
    if (this.analyseChartMode === 'compare') {
      this.updateCompareScrubIndex(idx);
    } else {
      this.updateScrubIndex(idx);
    }
  }

  formatRupeeWhole(value: number): string {
    const rounded = Math.round(value || 0);
    const sign = rounded < 0 ? '-' : '';
    return `${sign}₹${Math.abs(rounded).toLocaleString('en-IN')}`;
  }

  formatSignedRupeePnl(diff: number, pct: number): string {
    const sign = diff >= 0 ? '+' : '-';
    const amt = Math.abs(diff || 0).toLocaleString('en-IN', {
      minimumFractionDigits: 2,
      maximumFractionDigits: 2
    });
    const pctText = Number.isFinite(pct) ? pct.toFixed(2) : '0.00';
    return `${sign}₹${amt} (${pctText}%)`;
  }

  formatShortDateLabel(ymd: string): string {
    const parts = (ymd || '').split('-').map(Number);
    if (parts.length !== 3 || parts.some(isNaN)) return ymd;
    const months = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
    const [y, m, d] = parts;
    return `${String(d).padStart(2, '0')} ${months[(m - 1) % 12]} '${String(y).slice(-2)}`;
  }

  private formatAxisLabel(ymd: string): string {
    const parts = (ymd || '').split('-').map(Number);
    if (parts.length !== 3 || parts.some(isNaN)) return ymd;
    const months = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
    const [y, m, d] = parts;
    if (this.selectedAnalyseRange === '1M') {
      return `${String(d).padStart(2, '0')} ${months[(m - 1) % 12]}`;
    }
    return `${months[(m - 1) % 12]} '${String(y).slice(-2)}`;
  }

  private parseYmd(ymd: string): Date {
    const [y, m, d] = (ymd || '1970-01-01').split('-').map(Number);
    return new Date(y, (m || 1) - 1, d || 1);
  }

  private subtractMonthsClamped(dt: Date, months: number): Date {
    const targetMonth = dt.getMonth() - months;
    const first = new Date(dt.getFullYear(), targetMonth, 1);
    const maxDay = new Date(first.getFullYear(), first.getMonth() + 1, 0).getDate();
    return new Date(first.getFullYear(), first.getMonth(), Math.min(dt.getDate(), maxDay));
  }

  // ── Manual snapshot job trigger ───────────────────────────────
  triggerSnapshot(): void {
    if (this.isTriggeringSnapshot) return;
    this.isTriggeringSnapshot = true;
    this.familyService.triggerSnapshot().subscribe({
      next: () => {
        this.isTriggeringSnapshot = false;
        this.toastr.success('Snapshot triggered successfully.');
        this.loadAll(true);
        if (this.showAnalyseView) {
          this.loadAnalyseData();
        }
      },
      error: () => {
        this.isTriggeringSnapshot = false;
        this.toastr.error('Failed to trigger snapshot.');
      }
    });
  }
}
