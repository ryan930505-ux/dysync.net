<script setup lang="ts">
import { computed, onMounted, ref } from 'vue';
import { useRoute, useRouter } from 'vue-router';
import { useApiStore } from '@/store';
import FeedPage from '@/pages/feed/index.vue';

type BrowseTab = '' | 'favorite' | 'collect' | 'follow' | 'mix' | 'series' | 'authors';
type HomeTab = 'authors' | 'videos';

interface FeedSummary {
  accounts: { id: string; name: string }[];
  total: number;
  favorite: number;
  collect: number;
  follow: number;
  followAuthors?: number;
  mix: number;
  series: number;
  authors: number;
}

const route = useRoute();
const router = useRouter();
const summary = ref<FeedSummary | null>(null);

const activeTab = computed<BrowseTab>(() => {
  const tab = String(route.query.tab || '');
  if (tab === 'authors') return tab;
  if (['favorite', 'collect', 'follow', 'mix', 'series'].includes(tab)) return tab as BrowseTab;
  return '';
});

const feedHomeTab = computed<HomeTab>(() => (activeTab.value === 'authors' ? 'authors' : 'videos'));
const feedType = computed(() => ['favorite', 'collect', 'follow', 'mix', 'series'].includes(activeTab.value) ? activeTab.value : '');

const tabs = computed(() => [
  { key: '' as BrowseTab, label: '全部视频', count: summary.value?.total },
  { key: 'authors' as BrowseTab, label: '博主', count: summary.value?.authors },
  { key: 'favorite' as BrowseTab, label: '喜欢', count: summary.value?.favorite },
  { key: 'collect' as BrowseTab, label: '收藏', count: summary.value?.collect },
  { key: 'follow' as BrowseTab, label: '关注', count: summary.value?.followAuthors ?? summary.value?.follow },
  { key: 'mix' as BrowseTab, label: '合集', count: summary.value?.mix },
  { key: 'series' as BrowseTab, label: '短剧', count: summary.value?.series },
]);

function switchTab(tab: BrowseTab) {
  if (tab === activeTab.value) return;
  const query: Record<string, any> = { ...route.query };
  if (tab) query.tab = tab;
  else delete query.tab;
  delete query.tag;
  delete query.author;
  delete query.name;
  delete query.cate;
  delete query.collectionId;
  delete query.fauthor;
  router.replace({ path: '/douyin', query });
}

async function loadSummary() {
  try {
    const res: any = await useApiStore().FeedSummary(undefined);
    summary.value = res?.data || null;
  } catch (error) {
    console.error('加载视频统计失败：', error);
  }
}

function onSummaryChange(value: FeedSummary) {
  summary.value = value;
}

onMounted(loadSummary);
</script>

<template>
  <div class="douyin-unified">
    <FeedPage
      embedded
      :initial-home-tab="feedHomeTab"
      :initial-type="feedType"
      @summary-change="onSummaryChange"
    >
      <template #tabs>
        <nav class="unified-tabs unified-tabs-inline" aria-label="抖音视频视图">
          <button
            v-for="tab in tabs"
            :key="tab.key"
            type="button"
            :class="{ active: activeTab === tab.key }"
            @click="switchTab(tab.key)"
          >
            {{ tab.label }}<span v-if="tab.count !== undefined" class="unified-tab-count">{{ tab.count }}</span>
          </button>
        </nav>
      </template>
    </FeedPage>
  </div>
</template>

<style scoped>
.douyin-unified { min-width: 0; }
.unified-tabs {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 10px clamp(12px, 2vw, 24px) 0;
  flex-wrap: nowrap;
  overflow-x: auto;
  scrollbar-width: none;
  -webkit-overflow-scrolling: touch;
}
.unified-tabs::-webkit-scrollbar { display: none; }
.unified-tabs button {
  display: inline-flex;
  flex: 0 0 auto;
  align-items: center;
  gap: 4px;
  padding: 8px 16px;
  border: 1px solid rgba(140, 146, 170, .35);
  border-radius: 999px;
  background: transparent;
  color: inherit;
  font-size: 14px;
  white-space: nowrap;
  cursor: pointer;
}
.unified-tabs-inline { padding: 4px 0 2px; }
.unified-tabs button.active {
  border-color: #fe2c55;
  background: #fe2c55;
  color: #fff;
  font-weight: 600;
}
.unified-tab-count { font-size: 12px; opacity: .78; }
</style>
