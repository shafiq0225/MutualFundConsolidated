import { Component, OnDestroy, OnInit, inject } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { ToastrService } from 'ngx-toastr';
import { Subject, Subscription, debounceTime, forkJoin } from 'rxjs';

import { LogsService } from '../../core/services/logs.service';
import { AuthCookieService } from '../../core/services/auth-cookie.service';
import {
  ActivityAuditLogDto,
  ActivityLogsResponseDto,
  ApiLogsResponseDto,
  ApiRequestLogDto,
  LogMemberOptionDto,
  LogsFilterQuery,
  SystemLogsResponseDto
} from '../../core/models/logs.model';
import { LoadingSpinnerComponent } from '../../shared/components/loading-spinner/loading-spinner.component';

type LogsTab = 'api' | 'activity' | 'system';
type DatePreset = 'today' | '7d' | '30d' | 'all' | 'custom';

@Component({
  selector: 'app-logs',
  standalone: true,
  imports: [CommonModule, FormsModule, LoadingSpinnerComponent],
  templateUrl: './logs.component.html',
  styleUrls: ['./logs.component.scss']
})
export class LogsComponent implements OnInit, OnDestroy {
  private readonly logsService = inject(LogsService);
  private readonly authCookie = inject(AuthCookieService);
  private readonly router = inject(Router);
  private readonly toastr = inject(ToastrService);

  activeTab: LogsTab = 'api';
  loading = true;
  refreshing = false;

  members: LogMemberOptionDto[] = [];
  selectedMemberUserId = 'all';

  levelFilter = 'all';
  categoryFilter = 'all';
  searchQuery = '';
  fromDate = '';
  toDate = '';
  datePreset: DatePreset = '7d';

  expandedApiId: number | null = null;
  expandedActivityId: number | null = null;

  apiData: ApiLogsResponseDto = { items: [], totalCount: 0, errorCount: 0, warningCount: 0, avgDurationMs: 0 };
  activityData: ActivityLogsResponseDto = { items: [], totalCount: 0, authCount: 0, orderCount: 0, adminCount: 0 };
  systemData: SystemLogsResponseDto = { correctionLogs: [], jobLogs: [], correctionTotal: 0, jobTotal: 0, failedJobCount: 0 };

  private readonly searchTrigger$ = new Subject<void>();
  private searchSub?: Subscription;

  get isAdmin(): boolean {
    return this.authCookie.isAdmin();
  }

  get selectedMemberLabel(): string {
    if (this.selectedMemberUserId === 'all') return 'All Family Members';
    const found = this.members.find(m => m.userId === this.selectedMemberUserId);
    return found ? found.fullName : 'Selected Member';
  }

  ngOnInit(): void {
    this.applyPresetDates('7d', false);
    this.searchSub = this.searchTrigger$
      .pipe(debounceTime(300))
      .subscribe(() => this.loadLogs(false));

    this.loadInitial();
  }

  ngOnDestroy(): void {
    this.searchSub?.unsubscribe();
  }

  loadInitial(): void {
    this.loading = true;
    const filter = this.buildFilter();

    forkJoin({
      members: this.logsService.getMembers(),
      api: this.logsService.getApiLogs(filter),
      activity: this.logsService.getActivityLogs(filter),
      system: this.logsService.getSystemLogs(filter)
    }).subscribe({
      next: ({ members, api, activity, system }) => {
        this.members = members;
        this.apiData = api;
        this.activityData = activity;
        this.systemData = system;
        this.loading = false;
      },
      error: (err) => {
        this.loading = false;
        this.handleApiError(err, 'Failed to load application logs.');
      }
    });
  }

  loadLogs(showSpinner = false): void {
    if (showSpinner) this.loading = true;
    this.refreshing = true;
    const filter = this.buildFilter();

    forkJoin({
      api: this.logsService.getApiLogs(filter),
      activity: this.logsService.getActivityLogs(filter),
      system: this.logsService.getSystemLogs(filter)
    }).subscribe({
      next: ({ api, activity, system }) => {
        this.apiData = api;
        this.activityData = activity;
        this.systemData = system;
        this.loading = false;
        this.refreshing = false;
      },
      error: (err) => {
        this.loading = false;
        this.refreshing = false;
        this.handleApiError(err, 'Failed to refresh application logs.');
      }
    });
  }

  switchTab(tab: LogsTab): void {
    this.activeTab = tab;
    this.expandedApiId = null;
    this.expandedActivityId = null;
  }

  onMemberChange(): void {
    this.expandedApiId = null;
    this.expandedActivityId = null;
    this.loadLogs(false);
  }

  onFilterSelectChange(): void {
    this.loadLogs(false);
  }

  onSearchInput(): void {
    this.searchTrigger$.next();
  }

  onDateChange(which: 'from' | 'to', value: string): void {
    if (which === 'from') this.fromDate = value;
    if (which === 'to') this.toDate = value;

    if (this.fromDate && this.toDate && this.fromDate > this.toDate) {
      if (which === 'from') this.toDate = this.fromDate;
      else this.fromDate = this.toDate;
    }

    this.datePreset = 'custom';
    this.loadLogs(false);
  }

  applyPresetDates(preset: DatePreset, reload = true): void {
    this.datePreset = preset;
    const todayIst = this.getIstDateString(0);

    if (preset === 'today') {
      this.fromDate = todayIst;
      this.toDate = todayIst;
    } else if (preset === '7d') {
      this.fromDate = this.getIstDateString(-6);
      this.toDate = todayIst;
    } else if (preset === '30d') {
      this.fromDate = this.getIstDateString(-29);
      this.toDate = todayIst;
    } else if (preset === 'all') {
      this.fromDate = '';
      this.toDate = '';
    }

    if (reload) {
      this.loadLogs(false);
    }
  }

  resetFilters(): void {
    this.selectedMemberUserId = 'all';
    this.levelFilter = 'all';
    this.categoryFilter = 'all';
    this.searchQuery = '';
    this.expandedApiId = null;
    this.expandedActivityId = null;
    this.applyPresetDates('7d', true);
  }

  toggleApiDetail(row: ApiRequestLogDto): void {
    this.expandedApiId = this.expandedApiId === row.id ? null : row.id;
  }

  toggleActivityDetail(row: ActivityAuditLogDto): void {
    this.expandedActivityId = this.expandedActivityId === row.id ? null : row.id;
  }

  goToPermissions(): void {
    this.router.navigate(['/user']);
  }

  memberOptionLabel(m: LogMemberOptionDto): string {
    const tag = m.relation || m.roleName;
    return tag ? `${m.fullName} (${tag})` : m.fullName;
  }

  statusBadgeClass(code: number, level: string): string {
    if (level === 'Error' || code >= 500) return 'badge-err';
    if (level === 'Warning' || code >= 400) return 'badge-warn';
    return 'badge-ok';
  }

  private buildFilter(): LogsFilterQuery {
    return {
      memberUserId: this.selectedMemberUserId,
      level: this.levelFilter,
      category: this.categoryFilter,
      search: this.searchQuery,
      fromDate: this.fromDate || undefined,
      toDate: this.toDate || undefined,
      limit: 150
    };
  }

  private getIstDateString(dayOffset: number): string {
    const istOffsetMs = 330 * 60_000;
    const targetMs = Date.now() + istOffsetMs + dayOffset * 86_400_000;
    return new Date(targetMs).toISOString().slice(0, 10);
  }

  private handleApiError(err: { status?: number; error?: { error?: string } }, fallback: string): void {
    if (err?.status === 403 || err?.status === 401) {
      this.logsService.markRevoked();
      this.toastr.warning('Log viewing access is restricted to Admin or permitted users.');
      this.router.navigate(['/dashboard']);
      return;
    }
    this.toastr.error(err?.error?.error || fallback);
  }
}
