import { Injectable, inject, signal } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable, catchError, of, shareReplay, tap } from 'rxjs';
import { environment } from '../../../environments/environment';
import { HolidayStatusDto } from '../models/holiday-status.model';
import { AuthCookieService } from './auth-cookie.service';

@Injectable({ providedIn: 'root' })
export class HolidayService {
  private readonly http = inject(HttpClient);
  private readonly authCookie = inject(AuthCookieService);
  private readonly api = `${environment.apiUrl}/api/holiday-status`;

  private cache$: Observable<HolidayStatusDto | null> | null = null;
  private cachedUserKey: string | null = null;

  readonly dismissed = signal(false);

  getStatus(): Observable<HolidayStatusDto | null> {
    const user = this.authCookie.getUser();
    const userKey = (user?.raw['sub'] as string) ?? user?.email ?? null;
    if (userKey !== this.cachedUserKey) {
      this.cache$ = null;
      this.cachedUserKey = userKey;
      this.dismissed.set(false);
    }

    if (!this.cache$) {
      this.cache$ = this.http.get<HolidayStatusDto>(this.api).pipe(
        tap((status) => this.syncDismissedState(status)),
        catchError(() => of(null)),
        shareReplay(1)
      );
    }
    return this.cache$;
  }

  dismiss(status?: HolidayStatusDto | null): void {
    this.dismissed.set(true);
    const key = this.buildStorageKey(status);
    if (key) {
      try {
        sessionStorage.setItem(key, '1');
      } catch {
        // Ignore storage restriction cleanly
      }
    }
  }

  clearCache(): void {
    this.cache$ = null;
    this.cachedUserKey = null;
    this.dismissed.set(false);
  }

  private syncDismissedState(status: HolidayStatusDto | null): void {
    if (!status?.isHoliday) {
      this.dismissed.set(false);
      return;
    }
    const key = this.buildStorageKey(status);
    if (!key) {
      this.dismissed.set(false);
      return;
    }
    try {
      this.dismissed.set(sessionStorage.getItem(key) === '1');
    } catch {
      this.dismissed.set(false);
    }
  }

  private buildStorageKey(status?: HolidayStatusDto | null): string | null {
    if (!status?.isHoliday) return null;
    const rawDate = status.holidayDate?.slice(0, 10) || status.message;
    return `wp_holiday_banner_dismissed_${rawDate}`;
  }
}
