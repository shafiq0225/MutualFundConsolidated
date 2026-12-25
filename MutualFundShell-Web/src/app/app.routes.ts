import { Routes } from '@angular/router';
import { authGuard, requiresPermission, requiresLogsAccessGuard, adminOnlyGuard } from './core/guards/auth.guard';

// Keep core entry & primary routes eager; lazy-load secondary & heavy routes (e.g. chart.js)
import { LoginComponent } from './features/login/login.component';
import { RegisterComponent } from './features/register/register.component';
import { NavComponent } from './features/nav/nav.component';
import { OrdersComponent } from './features/orders/orders.component';
import { InvestorComponent } from './features/investor/investor.component';
import { DashboardComponent } from './features/dashboard/dashboard.component';

export const routes: Routes = [
  { path: '', redirectTo: 'login', pathMatch: 'full' },

  { path: 'login', component: LoginComponent, title: 'Login' },
  { path: 'register', component: RegisterComponent, title: 'Register' },

  { path: 'scheme', loadComponent: () => import('./features/schemes/schemes.component').then(m => m.SchemesComponent), title: 'Scheme Management', canActivate: [authGuard, requiresPermission('scheme.manage')] },
  { path: 'nav-comparison', component: NavComponent, title: 'NAV Comparison', canActivate: [authGuard] },
  { path: 'nav-comparison/scheme/:schemeCode', loadComponent: () => import('./features/scheme-details/scheme-details.component').then(m => m.SchemeDetailsComponent), title: 'Scheme Details', canActivate: [authGuard] },
  { path: 'user', loadComponent: () => import('./features/users/users.component').then(m => m.UsersComponent), title: 'User', canActivate: [authGuard, requiresPermission('user.manage')] },
  { path: 'pending-approvals', loadComponent: () => import('./features/users/pending/pending.component').then(m => m.PendingComponent), title: 'Pending Approvals', canActivate: [authGuard, requiresPermission('user.manage')] },
  { path: 'family-groups', loadComponent: () => import('./features/family/family.component').then(m => m.FamilyComponent), title: 'Family Groups', canActivate: [authGuard, requiresPermission('family.manage')] },

  { path: 'orders', component: OrdersComponent, title: 'Orders', canActivate: [authGuard, requiresPermission('order.view')] },
  { path: 'order-corrections', loadComponent: () => import('./features/order-corrections/order-corrections.component').then(m => m.OrderCorrectionsComponent), title: 'Order Corrections', canActivate: [authGuard, adminOnlyGuard] },
  { path: 'order-sanity-check', loadComponent: () => import('./features/order-sanity-check/order-sanity-check.component').then(m => m.OrderSanityCheckComponent), title: 'Sanity Check', canActivate: [authGuard, requiresPermission('order.view')] },
  { path: 'bulk-import', loadComponent: () => import('./features/bulk-import/bulk-import.component').then(m => m.BulkImportComponent), title: 'Bulk Import', canActivate: [authGuard, requiresPermission('order.add')] },
  { path: 'portfolio', component: InvestorComponent, title: 'Portfolio', canActivate: [authGuard, requiresPermission('investor.view')] },
  { path: 'analytics', loadComponent: () => import('./features/analytics/analytics.component').then(m => m.AnalyticsComponent), title: 'Analytics', canActivate: [authGuard, requiresPermission('investor.view')] },
  { path: 'logs', loadComponent: () => import('./features/logs/logs.component').then(m => m.LogsComponent), title: 'Application Logs', canActivate: [authGuard, requiresLogsAccessGuard] },

  { path: 'dashboard', component: DashboardComponent, title: 'Dashboard', canActivate: [authGuard] },

  { path: '**', redirectTo: 'dashboard' }
];
