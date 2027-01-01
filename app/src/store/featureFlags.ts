import { reactive } from 'vue';
import http from '@/store/http';

/**
 * 大菜单功能开关。
 * 直播录屏、音频导出均以“抖音授权”里的账号开关为准：
 * 只要还有一个账号开启，就保留对应菜单；全部关闭后隐藏。
 */
export const featureFlags = reactive({
  loaded: false,
  liveEnabled: true,
  audioEnabled: true,
});

let pendingRequest: Promise<void> | null = null;

function normalizeRecords(records: any[]) {
  let liveEnabled = false;
  let audioEnabled = false;

  for (const record of Array.isArray(records) ? records : []) {
    // 旧账号没有 downLive 字段时按开启处理，避免升级后菜单消失。
    if (record?.downLive !== false) liveEnabled = true;
    if (record?.downAudio === true) audioEnabled = true;
  }

  featureFlags.liveEnabled = liveEnabled;
  featureFlags.audioEnabled = audioEnabled;
  featureFlags.loaded = true;
}

export function applyCookieRecords(records: any[]) {
  normalizeRecords(records);
}

export function refreshFeatureFlags(force = false): Promise<void> {
  if (!force && featureFlags.loaded) return Promise.resolve();
  if (pendingRequest) return pendingRequest;

  pendingRequest = (async () => {
    const records: any[] = [];
    let pageIndex = 1;

    while (true) {
      const res: any = await http.request(
        '/api/config/paged',
        'post_json',
        { pageIndex, pageSize: 100 },
        { silent: true } as any,
      );
      const page = res?.data?.data || res?.data?.records || (Array.isArray(res?.data) ? res.data : []);
      records.push(...(Array.isArray(page) ? page : []));
      const total = Number(res?.data?.total || 0);
      if (!Array.isArray(page) || page.length === 0 || (total > 0 && records.length >= total)) break;
      pageIndex++;
    }

    normalizeRecords(records);
  })()
    .catch(() => {
      // 接口暂时失败时先保留菜单，避免网络抖动导致功能入口消失。
      featureFlags.liveEnabled = true;
      featureFlags.audioEnabled = true;
      featureFlags.loaded = false;
    })
    .finally(() => {
      pendingRequest = null;
    });

  return pendingRequest;
}
