import { Injectable, signal } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable, catchError, of } from 'rxjs';
import { environment } from '../../../environments/environment';

export interface DailyUpdateStatusDto {
  shouldShowBanner: boolean;
  isCalculationCompleted: boolean;
  yesterdayWasTradingDay: boolean;
  targetDate: string;
  currentIstTime: string;
  scheduleWindowIst: string;
}

@Injectable({ providedIn: 'root' })
export class DailyUpdateStatusService {
  private readonly api = `${environment.apiUrl}/api/portfolio/daily-update-status`;

  readonly dismissed = signal(false);

  constructor(private http: HttpClient) {}

  getStatus(): Observable<DailyUpdateStatusDto | null> {
    return this.http.get<DailyUpdateStatusDto>(this.api).pipe(
      catchError(() => of(null))
    );
  }

  dismiss(): void {
    this.dismissed.set(true);
  }
}
