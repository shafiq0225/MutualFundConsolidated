import { Injectable } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable } from 'rxjs';
import { environment } from '../../../environments/environment';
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

  constructor(private http: HttpClient) {}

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

  getOverview(): Observable<FamilyOverviewDto> {
    return this.http.get<FamilyOverviewDto>(this.api);
  }

  getMemberHoldings(userId: string): Observable<MemberHoldingsDto> {
    return this.http.get<MemberHoldingsDto>(`${this.api}/${userId}`);
  }

  triggerSnapshot(date?: Date): Observable<any> {
    const params = date ? `?date=${date.toISOString()}` : '';
    return this.http.post(`${this.jobsApi}/snapshot${params}`, {});
  }
}
