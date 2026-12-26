import { Injectable } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable, tap, shareReplay } from 'rxjs';
import { environment } from '../../../environments/environment';
import { AuthService } from './auth.service';
import { HoldingsService } from './holdings.service';
import {
  FamilyOverviewDto,
  MemberHoldingsDto,
  PortfolioAssetSplitResponseDto,
  PortfolioHistoryResponseDto,
  PortfolioMarketCapSplitResponseDto,
  PortfolioSchemeBreakdownResponseDto,
  PortfolioSchemeComparisonResponseDto
} from '../models/family-portfolio.model';

export interface PortfolioFilterParams {
  investorUserId?: string | null;
  schemeCode?: string | null;
  schemeCodes?: string[] | null;
  fromDate?: string | null;
  toDate?: string | null;
}

@Injectable({ providedIn: 'root' })
export class FamilyPortfolioService {
  private readonly api = `${environment.apiUrl}/api/familyportfolio`;
  private readonly jobsApi = `${environment.apiUrl}/api/jobs`;
  private readonly cacheTtlMs = 45_000;

  private summaryCache$: Observable<FamilyOverviewDto> | null = null;
  private summaryCachedAt = 0;
  private summaryUserKey: string | null = null;

  private fullCache$: Observable<FamilyOverviewDto> | null = null;
  private fullCachedAt = 0;
  private fullUserKey: string | null = null;
  private lastUserKey: string | null = null;

  constructor(
    private http: HttpClient,
    private auth: AuthService,
    private holdingsService: HoldingsService
  ) {
    this.lastUserKey = this.userKey();
    this.auth.currentUser$.subscribe(() => {
      const nextKey = this.userKey();
      if (nextKey !== this.lastUserKey) {
        this.lastUserKey = nextKey;
        this.clearCache();
      }
    });
  }

  getPortfolioHistory(params?: PortfolioFilterParams): Observable<PortfolioHistoryResponseDto> {
    const qs = this.buildPortfolioQuery(params);
    return this.http.get<PortfolioHistoryResponseDto>(
      `${environment.apiUrl}/api/portfolio/history${qs ? '?' + qs : ''}`
    );
  }

  getPortfolioAssetSplit(params?: PortfolioFilterParams): Observable<PortfolioAssetSplitResponseDto> {
    const qs = this.buildPortfolioQuery(params);
    return this.http.get<PortfolioAssetSplitResponseDto>(
      `${environment.apiUrl}/api/portfolio/asset-split${qs ? '?' + qs : ''}`
    );
  }

  getPortfolioMarketCapSplit(params?: PortfolioFilterParams): Observable<PortfolioMarketCapSplitResponseDto> {
    const qs = this.buildPortfolioQuery(params);
    return this.http.get<PortfolioMarketCapSplitResponseDto>(
      `${environment.apiUrl}/api/portfolio/market-cap-split${qs ? '?' + qs : ''}`
    );
  }

  getPortfolioSchemeBreakdown(params?: PortfolioFilterParams): Observable<PortfolioSchemeBreakdownResponseDto> {
    const qs = this.buildPortfolioQuery(params);
    return this.http.get<PortfolioSchemeBreakdownResponseDto>(
      `${environment.apiUrl}/api/portfolio/scheme-breakdown${qs ? '?' + qs : ''}`
    );
  }

  getPortfolioSchemeComparison(params?: PortfolioFilterParams): Observable<PortfolioSchemeComparisonResponseDto> {
    const qs = this.buildPortfolioQuery(params);
    return this.http.get<PortfolioSchemeComparisonResponseDto>(
      `${environment.apiUrl}/api/portfolio/scheme-comparison${qs ? '?' + qs : ''}`
    );
  }

  private buildPortfolioQuery(params?: PortfolioFilterParams): string {
    const query = new URLSearchParams();
    if (params?.investorUserId && params.investorUserId !== 'all' && params.investorUserId !== 'family') {
      query.set('investorUserId', params.investorUserId);
    }
    if (params?.schemeCode && params.schemeCode !== 'all') {
      query.set('schemeCode', params.schemeCode);
    }
    if (params?.schemeCodes && params.schemeCodes.length > 0) {
      query.set('schemeCodes', params.schemeCodes.join(','));
    }
    if (params?.fromDate) {
      query.set('fromDate', params.fromDate);
    }
    if (params?.toDate) {
      query.set('toDate', params.toDate);
    }
    return query.toString();
  }

  getOverview(includeHoldings = false, forceRefresh = false): Observable<FamilyOverviewDto> {
    const key = this.userKey();
    const now = Date.now();
    const fullFresh =
      this.fullCache$ !== null &&
      this.fullUserKey === key &&
      now - this.fullCachedAt < this.cacheTtlMs;

    if (!forceRefresh) {
      if (fullFresh) {
        return this.fullCache$!;
      }
      if (!includeHoldings) {
        const sumFresh =
          this.summaryCache$ !== null &&
          this.summaryUserKey === key &&
          now - this.summaryCachedAt < this.cacheTtlMs;
        if (sumFresh) {
          return this.summaryCache$!;
        }
      }
    }

    const url = includeHoldings ? `${this.api}?includeHoldings=true` : this.api;
    let req$: Observable<FamilyOverviewDto>;
    req$ = this.http.get<FamilyOverviewDto>(url).pipe(
      tap({
        next: () => {
          if (includeHoldings && this.fullCache$ === req$) {
            this.fullCachedAt = Date.now();
          } else if (!includeHoldings && this.summaryCache$ === req$) {
            this.summaryCachedAt = Date.now();
          }
        },
        error: () => {
          if (includeHoldings && this.fullCache$ === req$) {
            this.fullCache$ = null;
            this.fullCachedAt = 0;
            this.fullUserKey = null;
          } else if (!includeHoldings && this.summaryCache$ === req$) {
            this.summaryCache$ = null;
            this.summaryCachedAt = 0;
            this.summaryUserKey = null;
          }
        }
      }),
      shareReplay(1)
    );

    if (includeHoldings) {
      this.fullCache$ = req$;
      this.fullUserKey = key;
      this.fullCachedAt = now;
    } else {
      this.summaryCache$ = req$;
      this.summaryUserKey = key;
      this.summaryCachedAt = now;
    }
    return req$;
  }

  getMemberHoldings(userId: string): Observable<MemberHoldingsDto> {
    return this.http.get<MemberHoldingsDto>(`${this.api}/${userId}`);
  }

  triggerSnapshot(date?: Date): Observable<any> {
    const params = date ? `?date=${date.toISOString()}` : '';
    return this.http.post(`${this.jobsApi}/snapshot${params}`, {}).pipe(
      tap(() => {
        this.clearCache();
        this.holdingsService.clearCache();
      })
    );
  }

  clearCache(): void {
    this.summaryCache$ = null;
    this.summaryCachedAt = 0;
    this.summaryUserKey = null;
    this.fullCache$ = null;
    this.fullCachedAt = 0;
    this.fullUserKey = null;
  }

  private userKey(): string {
    const u = this.auth.getCurrentUser();
    return u ? `${u.sub ?? u.email ?? ''}|${u.role ?? ''}` : 'anon';
  }
}
