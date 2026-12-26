import { Component, OnInit, inject } from '@angular/core';
import { RouterOutlet, Router, NavigationEnd } from '@angular/router';
import { toSignal } from '@angular/core/rxjs-interop';
import { filter, map, startWith } from 'rxjs';
import { SidebarComponent } from './layout/sidebar/sidebar.component';
import { TopbarComponent } from './layout/topbar/topbar.component';
import { LayoutStateService } from './core/services/layout-state.service';
import { DeployMetadataService } from './core/services/deploy-metadata.service';
import { DemoBannerComponent } from './shared/components/demo-banner/demo-banner.component';
import { DailyUpdateBannerComponent } from './shared/components/daily-update-banner/daily-update-banner.component';
import { HolidayBannerComponent } from './shared/components/holiday-banner/holiday-banner.component';

// Routes that render full-bleed with no sidebar/topbar chrome. Written as
// prefix checks so a future full-page auth route (password reset, etc.)
// can opt in the same way — just add its prefix here.
const CHROME_LESS_PREFIXES = ['/login', '/register'];

// Valuation / P&L / NAV report routes where market holiday & pre-calculation notices apply.
const VALUATION_BANNER_PREFIXES = ['/dashboard', '/portfolio', '/analytics', '/nav-comparison'];

function isChromeLess(url: string): boolean {
  return CHROME_LESS_PREFIXES.some((prefix) => url.startsWith(prefix));
}

function isValuationBannerRoute(url: string): boolean {
  const cleanUrl = url.split('?')[0].split('#')[0];
  return VALUATION_BANNER_PREFIXES.some(
    (prefix) => cleanUrl === prefix || cleanUrl.startsWith(prefix + '/')
  );
}

@Component({
  selector: 'shell-root',
  standalone: true,
  imports: [RouterOutlet, SidebarComponent, TopbarComponent, DemoBannerComponent, DailyUpdateBannerComponent, HolidayBannerComponent],
  templateUrl: './app.html',
  styleUrl: './app.scss',
  host: {
    '[attr.data-ui-deployed-at]': 'deployMeta.uiDeployedAtIst()',
    '[attr.data-ui-deployed-at-utc]': 'deployMeta.uiDeployedAtUtc()',
    '[attr.data-api-deployed-at]': 'deployMeta.apiDeployedAtIst() || null',
    '[attr.data-api-deployed-at-utc]': 'deployMeta.apiDeployedAtUtc() || null'
  }
})
export class ShellRoot implements OnInit {
  readonly layout = inject(LayoutStateService);
  readonly deployMeta = inject(DeployMetadataService);
  private readonly router = inject(Router);

  ngOnInit(): void {
    this.deployMeta.ensureApiMetadataLoaded();
  }

  showChrome = toSignal(
    this.router.events.pipe(
      filter((e): e is NavigationEnd => e instanceof NavigationEnd),
      map((e) => !isChromeLess(e.urlAfterRedirects)),
      startWith(!isChromeLess(this.router.url))
    ),
    { initialValue: !isChromeLess(this.router.url) }
  );

  showValuationBanners = toSignal(
    this.router.events.pipe(
      filter((e): e is NavigationEnd => e instanceof NavigationEnd),
      map((e) => isValuationBannerRoute(e.urlAfterRedirects)),
      startWith(isValuationBannerRoute(this.router.url))
    ),
    { initialValue: isValuationBannerRoute(this.router.url) }
  );
}
