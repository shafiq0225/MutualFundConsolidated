import { Injectable } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable, map, shareReplay } from 'rxjs';
import { environment } from '../../../environments/environment';
import { AuthUserDto } from '../models/auth-user.model';

/**
 * Calls MutualFund.Auth.API directly — no gateway yet.
 * Source of truth for "who can be an investor" — replaces the old
 * approach of deriving investors from existing orders (which was
 * empty on a fresh DB with no orders yet).
 */
@Injectable({ providedIn: 'root' })
export class AuthUserService {
  private readonly api = `${environment.apiUrl}/api/users`;
  private readonly cacheTtlMs = 60_000;
  private cachedUsers$: Observable<AuthUserDto[]> | null = null;
  private cacheTimestamp = 0;

  constructor(private http: HttpClient) {}

  getAll(): Observable<AuthUserDto[]> {
    const now = Date.now();
    if (!this.cachedUsers$ || now - this.cacheTimestamp > this.cacheTtlMs) {
      this.cacheTimestamp = now;
      this.cachedUsers$ = this.http.get<AuthUserDto[]>(this.api).pipe(shareReplay(1));
    }
    return this.cachedUsers$;
  }

  clearCache(): void {
    this.cachedUsers$ = null;
  }

  /** Approved, active "User" role accounts — valid investors for orders. */
  getInvestors(): Observable<AuthUserDto[]> {
    return this.getAll().pipe(
      map(users => users.filter(u =>
        u.roleName === 'User' &&
        u.statusName === 'Approved' &&
        u.isActive))
    );
  }
}
