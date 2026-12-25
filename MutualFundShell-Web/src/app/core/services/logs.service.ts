import { Injectable, inject, signal } from '@angular/core';
import { HttpClient, HttpParams } from '@angular/common/http';
import { Observable, catchError, map, of, tap } from 'rxjs';
import { environment } from '../../../environments/environment';
import { AuthCookieService } from './auth-cookie.service';
import {
  ActivityLogsResponseDto,
  ApiLogsResponseDto,
  LogMemberOptionDto,
  LogsFilterQuery,
  SystemLogsResponseDto
} from '../models/logs.model';

@Injectable({ providedIn: 'root' })
export class LogsService {
  private readonly http = inject(HttpClient);
  private readonly authCookie = inject(AuthCookieService);
  private readonly api = `${environment.apiUrl}/api/logs`;

  /**
   * Tracks live `logs.view` authorization from `/api/logs/access` for non-Admin users
   * so granting or revoking log access reflects without requiring re-login.
   */
  readonly liveCanViewLogs = signal<boolean | null>(null);
  private checkedToken: string | null = null;

  reset(): void {
    this.checkedToken = null;
    if (this.liveCanViewLogs() !== null) {
      this.liveCanViewLogs.set(null);
    }
  }

  refreshLiveAccess(force = false): Observable<boolean> {
    const user = this.authCookie.getUser();
    const token = this.authCookie.getToken();
    if (!user || !token) {
      this.reset();
      return of(false);
    }

    if (this.authCookie.isAdmin()) {
      this.checkedToken = token;
      this.liveCanViewLogs.set(true);
      return of(true);
    }

    if (!force && this.checkedToken === token && this.liveCanViewLogs() !== null) {
      return of(this.liveCanViewLogs() === true);
    }

    return this.http.get<{ canViewLogs: boolean }>(`${this.api}/access`).pipe(
      map(res => !!res?.canViewLogs),
      tap(allowed => {
        this.checkedToken = token;
        this.liveCanViewLogs.set(allowed);
      }),
      catchError(() => {
        const fallback = this.authCookie.canManage('logs.view');
        this.checkedToken = token;
        this.liveCanViewLogs.set(fallback);
        return of(fallback);
      })
    );
  }

  markRevoked(): void {
    this.checkedToken = this.authCookie.getToken();
    this.liveCanViewLogs.set(false);
  }

  canDisplayNavItem(): boolean {
    const user = this.authCookie.getUser();
    const token = this.authCookie.getToken();
    if (!user || !token) return false;
    if (this.authCookie.isAdmin()) return true;

    if (this.checkedToken === token && this.liveCanViewLogs() !== null) {
      return this.liveCanViewLogs() === true;
    }
    return this.authCookie.canManage('logs.view');
  }

  getMembers(): Observable<LogMemberOptionDto[]> {
    return this.http.get<LogMemberOptionDto[]>(`${this.api}/members`);
  }

  getApiLogs(filter: LogsFilterQuery): Observable<ApiLogsResponseDto> {
    return this.http.get<ApiLogsResponseDto>(`${this.api}/api`, {
      params: this.buildParams(filter, { includeLevel: true })
    });
  }

  getActivityLogs(filter: LogsFilterQuery): Observable<ActivityLogsResponseDto> {
    return this.http.get<ActivityLogsResponseDto>(`${this.api}/activity`, {
      params: this.buildParams(filter, { includeCategory: true })
    });
  }

  getSystemLogs(filter: LogsFilterQuery): Observable<SystemLogsResponseDto> {
    return this.http.get<SystemLogsResponseDto>(`${this.api}/system`, {
      params: this.buildParams(filter, {})
    });
  }

  private buildParams(
    filter: LogsFilterQuery,
    opts: { includeLevel?: boolean; includeCategory?: boolean }
  ): HttpParams {
    let params = new HttpParams();
    if (filter.memberUserId && filter.memberUserId !== 'all') {
      params = params.set('memberUserId', filter.memberUserId);
    }
    if (opts.includeLevel && filter.level && filter.level !== 'all') {
      params = params.set('level', filter.level);
    }
    if (opts.includeCategory && filter.category && filter.category !== 'all') {
      params = params.set('category', filter.category);
    }
    if (filter.search?.trim()) {
      params = params.set('search', filter.search.trim());
    }
    if (filter.fromDate) {
      params = params.set('fromDate', filter.fromDate);
    }
    if (filter.toDate) {
      params = params.set('toDate', filter.toDate);
    }
    if (filter.limit) {
      params = params.set('limit', String(filter.limit));
    }
    return params;
  }
}
