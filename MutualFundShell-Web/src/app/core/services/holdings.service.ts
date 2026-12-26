import { Injectable } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable, tap, shareReplay } from 'rxjs';
import { environment } from '../../../environments/environment';
import { HoldingDto } from '../models/holding.model';
import { AuthService } from './auth.service';

@Injectable({ providedIn: 'root' })
export class HoldingsService {
  private readonly api = `${environment.apiUrl}/api/portfolio/holdings`;
  private readonly cacheTtlMs = 45_000;

  private cache$: Observable<HoldingDto[]> | null = null;
  private cachedAt = 0;
  private cachedUserKey: string | null = null;
  private lastUserKey: string | null = null;

  constructor(private http: HttpClient, private auth: AuthService) {
    this.lastUserKey = this.userKey();
    this.auth.currentUser$.subscribe(() => {
      const nextKey = this.userKey();
      if (nextKey !== this.lastUserKey) {
        this.lastUserKey = nextKey;
        this.clearCache();
      }
    });
  }

  getAll(forceRefresh = false): Observable<HoldingDto[]> {
    const key = this.userKey();
    const isFresh =
      this.cache$ !== null &&
      this.cachedUserKey === key &&
      Date.now() - this.cachedAt < this.cacheTtlMs;

    if (!forceRefresh && isFresh) {
      return this.cache$!;
    }

    let req$: Observable<HoldingDto[]>;
    req$ = this.http.get<HoldingDto[]>(this.api).pipe(
      tap({
        next: () => {
          if (this.cache$ === req$) {
            this.cachedAt = Date.now();
          }
        },
        error: () => {
          if (this.cache$ === req$) {
            this.clearCache();
          }
        }
      }),
      shareReplay(1)
    );

    this.cache$ = req$;
    this.cachedUserKey = key;
    this.cachedAt = Date.now();
    return req$;
  }

  clearCache(): void {
    this.cache$ = null;
    this.cachedAt = 0;
    this.cachedUserKey = null;
  }

  private userKey(): string {
    const u = this.auth.getCurrentUser();
    return u ? `${u.sub ?? u.email ?? ''}|${u.role ?? ''}` : 'anon';
  }
}
