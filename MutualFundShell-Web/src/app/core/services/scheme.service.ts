import { Injectable } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable, shareReplay, tap } from 'rxjs';
import { environment } from '../../../environments/environment';
import {
    SchemeEnrollmentDto,
    CreateSchemeEnrollmentDto,
    UpdateSchemeEnrollmentDto
} from '../models/scheme.model';

@Injectable({ providedIn: 'root' })
export class SchemeService {
    private readonly api = `${environment.apiUrl}/api/schemeenrollment`;
    private readonly cacheTtlMs = 60_000;
    private cachedApproved$: Observable<SchemeEnrollmentDto[]> | null = null;
    private cacheTimestamp = 0;

    constructor(private http: HttpClient) { }

    getAll(): Observable<SchemeEnrollmentDto[]> {
        return this.http.get<SchemeEnrollmentDto[]>(this.api);
    }

    getApproved(): Observable<SchemeEnrollmentDto[]> {
        const now = Date.now();
        if (!this.cachedApproved$ || now - this.cacheTimestamp > this.cacheTtlMs) {
            this.cacheTimestamp = now;
            this.cachedApproved$ = this.http
                .get<SchemeEnrollmentDto[]>(`${this.api}/approved`)
                .pipe(shareReplay(1));
        }
        return this.cachedApproved$;
    }

    clearApprovedCache(): void {
        this.cachedApproved$ = null;
    }

    getByCode(schemeCode: string): Observable<SchemeEnrollmentDto> {
        return this.http.get<SchemeEnrollmentDto>(`${this.api}/${schemeCode}`);
    }

    create(dto: CreateSchemeEnrollmentDto): Observable<SchemeEnrollmentDto> {
        return this.http.post<SchemeEnrollmentDto>(this.api, dto).pipe(
            tap(() => this.clearApprovedCache())
        );
    }

    update(schemeCode: string, dto: UpdateSchemeEnrollmentDto): Observable<SchemeEnrollmentDto> {
        return this.http.put<SchemeEnrollmentDto>(`${this.api}/${schemeCode}`, dto).pipe(
            tap(() => this.clearApprovedCache())
        );
    }

    updateFundApproval(fundCode: string, isApproved: boolean): Observable<any> {
        return this.http.put(
            `${environment.apiUrl}/api/fundapproval/${fundCode}`,
            null,
            { params: { isApproved: isApproved.toString() } }
        ).pipe(
            tap(() => this.clearApprovedCache())
        );
    }
}
