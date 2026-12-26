import {
  Component, Input, OnInit, inject, signal, computed
} from '@angular/core';
import { CommonModule } from '@angular/common';
import { HolidayStatusDto } from '../../../core/models/holiday-status.model';
import { HolidayService } from '../../../core/services/holiday.service';
import { AuthCookieService } from '../../../core/services/auth-cookie.service';

@Component({
  selector: 'app-holiday-banner',
  standalone: true,
  imports: [CommonModule],
  templateUrl: './holiday-banner.component.html',
  styleUrls: ['./holiday-banner.component.scss']
})
export class HolidayBannerComponent implements OnInit {
  private readonly holidayService = inject(HolidayService);
  private readonly authCookie = inject(AuthCookieService);

  @Input() status?: HolidayStatusDto | null;
  private readonly loadedStatus = signal<HolidayStatusDto | null>(null);

  readonly activeStatus = computed(() => this.status ?? this.loadedStatus());
  readonly dismissed = this.holidayService.dismissed;

  ngOnInit(): void {
    if (this.status !== undefined || !this.authCookie.getUser()) {
      return;
    }

    this.holidayService.getStatus().subscribe((res) => {
      this.loadedStatus.set(res?.isHoliday ? res : null);
    });
  }

  dismiss(): void {
    this.holidayService.dismiss(this.activeStatus());
  }
}
