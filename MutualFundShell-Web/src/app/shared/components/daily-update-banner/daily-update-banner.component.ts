import { Component, OnDestroy, OnInit, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { Subscription, interval, startWith, switchMap, takeWhile } from 'rxjs';
import { AuthService } from '../../../core/services/auth.service';
import { DailyUpdateStatusService } from '../../../core/services/daily-update-status.service';

@Component({
  selector: 'app-daily-update-banner',
  standalone: true,
  imports: [CommonModule],
  templateUrl: './daily-update-banner.component.html',
  styleUrl: './daily-update-banner.component.scss'
})
export class DailyUpdateBannerComponent implements OnInit, OnDestroy {
  private readonly authService = inject(AuthService);
  private readonly statusService = inject(DailyUpdateStatusService);

  readonly visible = signal(false);
  readonly dismissed = this.statusService.dismissed;

  private pollSub: Subscription | null = null;

  ngOnInit(): void {
    if (!this.authService.isLoggedIn() || this.dismissed()) {
      return;
    }

    // Check immediately, then re-check every 60s only while banner is active
    // so it hides automatically as soon as the 5:00-5:15 AM job completes.
    this.pollSub = interval(60_000)
      .pipe(
        startWith(0),
        switchMap(() => this.statusService.getStatus()),
        takeWhile((status) => Boolean(status?.shouldShowBanner), true)
      )
      .subscribe((status) => {
        this.visible.set(Boolean(status?.shouldShowBanner));
      });
  }

  dismiss(): void {
    this.statusService.dismiss();
  }

  ngOnDestroy(): void {
    this.pollSub?.unsubscribe();
  }
}
