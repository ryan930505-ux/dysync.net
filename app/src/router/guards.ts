import { NavigationGuard, NavigationHookAfter } from 'vue-router';
import http from '@/store/http';
import { useAccountStore } from '@/store';
import { useAuthStore } from '@/plugins';
import NProgress from 'nprogress';
import 'nprogress/nprogress.css';
import router from '@/router';
import { featureFlags, refreshFeatureFlags } from '@/store/featureFlags';

NProgress.configure({ showSpinner: false });

interface NaviGuard {
  before?: NavigationGuard;
  after?: NavigationHookAfter;
}

// 全端统一使用同一套后台界面（stepin 本身会在窄屏自动收起侧边栏为抽屉菜单），
// 不再按设备跳转到单独的 /mobile 页面，避免手机与电脑看到两套不同界面。
const MobileRedirectGuard: NavigationGuard = function (to, _from, next) {
  if (to.path === '/mobile') {
    next({ path: '/dashboard', replace: true });
    return;
  }
  next();
};
const loginGuard: NavigationGuard = async function (to, from, next) {
  const isAuthorized = http.checkAuthorization();

  // Skip the login screen when a cached token is available.
  if (isAuthorized && (to.path === '/' || to.path === '/login')) {
    next('/dashboard');
    return;
  }

  if (!isAuthorized && !/^\/(init|login|home|mobile)?$/.test(to.path)) {
    console.log(to.fullPath)
    const account = useAccountStore();
    account.setLogged(false);
    next('/login');
  } else {
    next();
  }
};
const dynamicinitRoute = {
  path: '/',
  name: 'login',
  redirect: '/login',
  meta: {
    title: '登录',
    renderMenu: false,
    icon: 'CreditCardOutlined',
  },
  children: null,
  component: () => import('@/pages/login'),
};

const InitGuard: NavigationGuard = function (to, from, next) {
  if (to.fullPath != '/login') {
    if (!router.hasRoute('login')) {
      router.addRoute(dynamicinitRoute);
    }
    next('/login');
  } else {
    next();
  }
};

// 进度条
const ProgressGuard: NaviGuard = {
  before(to, from, next) {
    NProgress.start();
    next();
  },
  after(to, from) {
    NProgress.done();
  },
};

const FeatureFlagGuard: NavigationGuard = async function (to, _from, next) {
  if (!http.checkAuthorization()) {
    next();
    return;
  }

  await refreshFeatureFlags();

  if (to.path === '/live' && !featureFlags.liveEnabled) {
    next({ path: '/dashboard', replace: true });
    return;
  }

  if (to.path === '/audio-exports' && !featureFlags.audioEnabled) {
    next({ path: '/dashboard', replace: true });
    return;
  }

  next();
};

const AuthGuard: NaviGuard = {
  before(to, from, next) {
    const { hasAuthority } = useAuthStore();
    if (to.meta?.permission && !hasAuthority(to.meta?.permission)) {
      next({ name: '403', query: { permission: to.meta.permission, path: to.fullPath } });
    } else {
      next();
    }
  },
};

const ForbiddenGuard: NaviGuard = {
  before(to, from, next) {
    if (to.name === '403' && (to.query.permission || to.query.path)) {
      to.fullPath = to.fullPath
        .replace(/permission=[^&=]*&?/, '')
        .replace(/&?path=[^&=]*&?/, '')
        .replace(/\?$/, '');
      to.params.permission = to.query.permission;
      to.params.path = to.query.path;
      delete to.query.permission;
      delete to.query.path;
    }
    next();
  },
};

// 兼容旧地址：历史书签/缓存里的 #/mobile 统一回到主界面
window.addEventListener('load', () => {
  const currentHashPath = window.location.hash.split('?')[0];
  if (currentHashPath === '#/mobile') {
    router.replace('/dashboard').catch(() => {});
  }
});

export default {
  before: [ProgressGuard.before, MobileRedirectGuard, loginGuard, FeatureFlagGuard, AuthGuard.before, ForbiddenGuard.before],
  after: [ProgressGuard.after],
};
