import { DOCUMENT } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import { catchError, EMPTY } from 'rxjs';
import { environment } from '../../../environments/environment';

/**
 * Tracks UI and API build/deployment timestamps for inspection in Browser DevTools
 * (<meta> tags in <head> and data-* attributes on <shell-root>) with zero visible UI.
 */
@Injectable({ providedIn: 'root' })
export class DeployMetadataService {
  private readonly doc = inject(DOCUMENT);
  private readonly http = inject(HttpClient);
  private apiProbeStarted = false;

  readonly uiDeployedAtIst = signal<string>(this.readMeta('ui-deployed-at-ist') || 'local-dev');
  readonly uiDeployedAtUtc = signal<string>(this.readMeta('ui-deployed-at-utc') || 'local-dev');
  readonly apiDeployedAtIst = signal<string>(this.readMeta('api-deployed-at-ist') || '');
  readonly apiDeployedAtUtc = signal<string>(this.readMeta('api-deployed-at-utc') || '');

  setApiDeployment(ist?: string | null, utc?: string | null): void {
    const cleanIst = ist?.trim();
    const cleanUtc = utc?.trim();
    if (cleanIst && this.apiDeployedAtIst() !== cleanIst) {
      this.apiDeployedAtIst.set(cleanIst);
      this.upsertMeta('api-deployed-at-ist', cleanIst);
    }
    if (cleanUtc && this.apiDeployedAtUtc() !== cleanUtc) {
      this.apiDeployedAtUtc.set(cleanUtc);
      this.upsertMeta('api-deployed-at-utc', cleanUtc);
    }
  }

  ensureApiMetadataLoaded(): void {
    if (this.apiDeployedAtIst() || this.apiProbeStarted) return;
    this.apiProbeStarted = true;
    this.http
      .get<{ deployedAtIst?: string; deployedAtUtc?: string }>(`${environment.apiUrl}/health`)
      .pipe(catchError(() => EMPTY))
      .subscribe((res) => {
        this.setApiDeployment(res?.deployedAtIst, res?.deployedAtUtc);
      });
  }

  private readMeta(name: string): string {
    return this.doc.querySelector(`meta[name="${name}"]`)?.getAttribute('content')?.trim() || '';
  }

  private upsertMeta(name: string, content: string): void {
    let tag = this.doc.querySelector(`meta[name="${name}"]`);
    if (!tag) {
      tag = this.doc.createElement('meta');
      tag.setAttribute('name', name);
      this.doc.head?.appendChild(tag);
    }
    tag.setAttribute('content', content);
  }
}
