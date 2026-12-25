import { Component, computed, inject } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterLink, Router, NavigationEnd } from '@angular/router';
import { filter, map, startWith } from 'rxjs';
import { takeUntilDestroyed, toSignal } from '@angular/core/rxjs-interop';
import { LayoutStateService } from '../../core/services/layout-state.service';
import { AuthCookieService } from '../../core/services/auth-cookie.service';
import { LogsService } from '../../core/services/logs.service';

interface NavItem {
  label: string;
  icon: string;
  route: string;
  /** Shows a small "Soon" badge — the route still navigates to a placeholder page. */
  soon: boolean;
  /**
   * Permission code an Employee needs to see this item; Admin always
   * passes. Omit entirely for items open to every role (e.g. NAV
   * Comparison, which is AllRoles at the API too — see
   * NavComparisonController).
   */
  requiresPermission?: string;
  adminOnly?: boolean;
}

@Component({
  selector: 'shell-sidebar',
  standalone: true,
  imports: [CommonModule, RouterLink],
  templateUrl: './sidebar.component.html',
  styleUrl: './sidebar.component.scss'
})
export class SidebarComponent {
  readonly layout = inject(LayoutStateService);
  private readonly authCookie = inject(AuthCookieService);
  private readonly logsService = inject(LogsService);
  private readonly router = inject(Router);

  private readonly allNavItems: NavItem[] = [
    { label: 'Dashboard', icon: 'fa-gauge-high', route: '/dashboard', soon: false },
    { label: 'User', icon: 'fa-user', route: '/user', soon: false, requiresPermission: 'user.manage' },
    { label: 'Pending Approvals', icon: 'fa-hourglass-half', route: '/pending-approvals', soon: false, requiresPermission: 'user.manage' },
    { label: 'Family Groups', icon: 'fa-people-roof', route: '/family-groups', soon: false, requiresPermission: 'family.manage' },
    { label: 'Scheme', icon: 'fa-list-check', route: '/scheme', soon: false, requiresPermission: 'scheme.manage' },
    { label: 'NAV Comparison', icon: 'fa-chart-line', route: '/nav-comparison', soon: false },
    { label: 'Orders', icon: 'fa-receipt', route: '/orders', soon: false, requiresPermission: 'order.view' },
    { label: 'Sanity Check', icon: 'fa-shield-halved', route: '/order-sanity-check', soon: false, requiresPermission: 'order.view' },
    { label: 'Portfolio', icon: 'fa-wallet', route: '/portfolio', soon: false, requiresPermission: 'investor.view' },
    { label: 'Analytics', icon: 'fa-chart-column', route: '/analytics', soon: false, requiresPermission: 'investor.view' },
    { label: 'Logs', icon: 'fa-clipboard-list', route: '/logs', soon: false, requiresPermission: 'logs.view' }
  ];

  // Triggered on every NavigationEnd AND re-evaluated reactively when live logs access signal changes.
  private readonly navTick = toSignal(
    this.router.events.pipe(
      filter((e): e is NavigationEnd => e instanceof NavigationEnd),
      startWith(null),
      map(() => Date.now())
    ),
    { initialValue: 0 }
  );

  constructor() {
    this.router.events
      .pipe(
        filter((e): e is NavigationEnd => e instanceof NavigationEnd),
        startWith(null),
        takeUntilDestroyed()
      )
      .subscribe(() => {
        if (!this.authCookie.getUser()) {
          this.logsService.reset();
        } else if (!this.authCookie.isAdmin()) {
          this.logsService.refreshLiveAccess().subscribe();
        }
      });
  }

  navItems = computed(() => {
    this.navTick();
    this.logsService.liveCanViewLogs();
    return this.visibleNavItems();
  });

  currentUrl = toSignal(
    this.router.events.pipe(
      filter((e): e is NavigationEnd => e instanceof NavigationEnd),
      startWith(null),
      map(() => this.router.url)
    ),
    { initialValue: this.router.url }
  );

  isItemActive(item: NavItem): boolean {
    const url = (this.currentUrl() || '').split('?')[0];
    if (item.route === '/orders') {
      return url === '/orders' || url.startsWith('/orders/') || url.startsWith('/bulk-import') || url.startsWith('/order-corrections');
    }
    return url === item.route || url.startsWith(item.route + '/');
  }

  private visibleNavItems(): NavItem[] {
    return this.allNavItems.filter((item) => {
      if (item.adminOnly && !this.authCookie.isAdmin()) return false;
      if (!item.requiresPermission) return true;
      if (item.requiresPermission === 'logs.view') {
        return this.logsService.canDisplayNavItem();
      }
      return this.authCookie.canManage(item.requiresPermission);
    });
  }
}