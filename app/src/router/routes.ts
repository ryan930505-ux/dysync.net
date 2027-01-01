import { RouteRecordRaw } from 'vue-router';

const routes: RouteRecordRaw[] = [
  {
    path: '/',
    redirect: '/dashboard',
    meta: {
      title: '首页',
      renderMenu: false,
      icon: 'CreditCardOutlined',
    },
  },

  {
    path: '/front',
    name: '前端',
    meta: {
      renderMenu: false,
    },
    component: () => import('@/components/layout/FrontView.vue'),
    children: [
      {
        path: '/login',
        name: '登录',
        meta: {
          icon: 'LoginOutlined',
          view: 'blank',
          target: '_blank',
          cacheable: false,
        },
        component: () => import('@/pages/login'),
      },
      {
        path: '/init',
        name: 'init',
        meta: {
          icon: 'LoginOutlined',
          view: 'blank',
          target: '_blank',
          cacheable: false,
        },
        children: null,
        component: () => import('@/pages/desk/index.vue'),
      },
      {
        path: '/author-videos',
        name: 'author-videos',
        meta: {
          renderMenu: false,
          view: 'blank',
          target: '_blank',
          cacheable: false,
        },
        component: () => import('@/pages/workplace/AuthorVideos.vue'),
      },
      {
        // 手机端的「我的抖音」：全屏独立页面
        path: '/me',
        name: 'me',
        meta: {
          renderMenu: false,
          view: 'blank',
          target: '_blank',
          cacheable: false,
        },
        component: () => import('@/pages/feed/index.vue'),
      },
    ],
  },
  {
    path: '/403',
    name: '403',
    props: true,
    meta: {
      renderMenu: false,
    },
    component: () => import('@/pages/Exp403.vue'),
  },

  {
    path: '/dashboard',
    name: '数据看板',
    meta: {
      icon: 'RadarChartOutlined',
      view: 'self',
      target: '_self',
      renderMenu: true,
      cacheable: false,
    },
    component: () => import('@/pages/workplace/statics.vue'),
  },
  {
    path: '/douyin',
    name: '我的抖音',
    meta: {
      title: '刷视频',
      icon: 'PlayCircleOutlined',
      view: 'self',
      target: '_self',
      renderMenu: true,
      cacheable: false,
    },
    component: () => import('@/pages/douyin/index.vue'),
  },
  {
    path: '/workplace',
    name: '同步记录',
    redirect: '/douyin',
    meta: {
      icon: 'SwapOutlined',
      view: 'self',
      target: '_self',
      renderMenu: false,
      cacheable: false,
    },
  },
  {
    path: '/spark',
    name: '续火花',
    meta: { icon: 'FireOutlined', view: 'self', target: '_self', renderMenu: true, cacheable: false },
    component: () => import('@/pages/spark/index.vue'),
  },
  {
    path: '/audio-exports',
    name: '音频导出',
    meta: { icon: 'CustomerServiceOutlined', view: 'self', target: '_self', renderMenu: true, cacheable: false },
    component: () => import('@/pages/audio/index.vue'),
  },
  {
    path: '/live',
    name: '直播录屏',
    meta: { icon: 'VideoCameraOutlined', view: 'self', target: '_self', renderMenu: true, cacheable: false },
    component: () => import('@/pages/live/index.vue'),
  },
  {
    path: '/follow',
    name: '关注列表',
    meta: {
      icon: 'HeartOutlined',
      view: 'self',
      target: '_self',
      renderMenu: true,
      cacheable: false,
    },
    component: () => import('@/pages/followd/index.vue'),
  },
  {
    path: '/cok',
    name: '抖音授权',
    redirect: to => ({ path: '/set', query: { ...to.query, tab: 'cookie' } }),
    meta: {
      icon: 'SafetyCertificateOutlined',
      view: 'self',
      target: '_self',
      renderMenu: false,
      cacheable: false,
    },
  },

  {
    path: '/set',
    name: '系统配置',
    meta: {
      icon: 'SettingOutlined',
      view: 'self',
      target: '_self',
      renderMenu: true,
      cacheable: false,
    },
    component: () => import('@/pages/set/AppSet.vue'),
  },
  {
    path: '/logs',
    name: '系统日志',
    meta: {
      icon: 'UnorderedListOutlined',
      view: 'self',
      target: '_self',
      renderMenu: true,
      cacheable: false,
    },
    component: () => import('@/pages/mylogs/MyLogs.vue'),
  },
  {
    path: '/:pathMatch(.*)*',
    name: '404',
    props: true,
    meta: {
      icon: 'CreditCardOutlined',
      renderMenu: false,
      cacheable: false,
      _is404Page: true,
    },
    component: () => import('@/pages/Exp404.vue'),
  },
];

export default routes;
