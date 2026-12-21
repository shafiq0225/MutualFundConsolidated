import { Injectable } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable } from 'rxjs';
import { environment } from '../../../environments/environment';
import {
  FamilyOverviewDto,
  MemberHoldingsDto,
  PortfolioHistoryResponseDto
} from '../models/family-portfolio.model';

@Injectable({ providedIn: 'root' })
export class FamilyPortfolioService {
  private readonly api = `${environment.apiUrl}/api/familyportfolio`;
  private readonly jobsApi = `${environment.apiUrl}/api/jobs`;

  constructor(private http: HttpClient) {}

  getPortfolioHistory(params?: {
    investorUserId?: string | null;
    schemeCode?: string | null;
    fromDate?: string | null;
    toDate?: string | null;
  }): Observable<PortfolioHistoryResponseDto> {
    const query = new URLSearchParams();
    if (params?.investorUserId && params.investorUserId !== 'all' && params.investorUserId !== 'family') {
      query.set('investorUserId', params.investorUserId);
    }
    if (params?.schemeCode && params.schemeCode !== 'all') {
      query.set('schemeCode', params.schemeCode);
    }
    if (params?.fromDate) {
      query.set('fromDate', params.fromDate);
    }
    if (params?.toDate) {
      query.set('toDate', params.toDate);
    }
    const qs = query.toString();
    return this.http.get<PortfolioHistoryResponseDto>(
      `${environment.apiUrl}/api/portfolio/history${qs ? '?' + qs : ''}`
    );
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
