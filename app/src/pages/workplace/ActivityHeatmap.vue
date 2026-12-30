<template>
  <section class="activity-heatmap" :class="{ aurora, dark }">
    <div class="heatmap-header">
      <div class="heatmap-heading">
        <h2 class="section-title">一年活跃度</h2>
        <p class="heatmap-subtitle">
          过去一年每天同步的视频数量<span v-if="total > 0">，共 {{ total.toLocaleString() }} 个视频</span>
        </p>
      </div>
      <span v-if="rangeText" class="heatmap-range">{{ rangeText }}</span>
    </div>

    <div v-if="loading" class="heatmap-loading">
      <a-spin size="small" />
    </div>
    <div v-else-if="!days.length" class="heatmap-empty">暂无同步记录</div>
    <div v-else class="heatmap-body">
      <div class="heatmap-scroll">
        <div class="heatmap-inner">
          <div class="heatmap-months" :style="{ gridTemplateColumns: `repeat(${weekCount}, minmax(0, 1fr))` }">
            <span v-for="(label, i) in monthLabels" :key="i" class="heatmap-month">{{ label }}</span>
          </div>
          <div class="heatmap-grid" :style="{ gridTemplateColumns: `repeat(${weekCount}, minmax(0, 1fr))` }">
            <span
              v-for="(cell, i) in cells"
              :key="i"
              class="heatmap-cell"
              :class="cell ? `level-${cell.level}` : 'blank'"
              :title="cell ? `${cell.date}：同步 ${cell.count} 个视频` : undefined"
            ></span>
          </div>
        </div>
      </div>

      <div class="heatmap-footer">
        <span class="heatmap-hint">每个小格代表一天，颜色越深表示当天同步的视频越多</span>
        <div class="heatmap-legend">
          <span>少</span>
          <span class="heatmap-cell level-0"></span>
          <span class="heatmap-cell level-1"></span>
          <span class="heatmap-cell level-2"></span>
          <span class="heatmap-cell level-3"></span>
          <span class="heatmap-cell level-4"></span>
          <span>多</span>
        </div>
      </div>
    </div>
  </section>
</template>

<script lang="ts" setup>
import { computed, onMounted, ref } from 'vue';
import { useApiStore } from '@/store';
import { aurora, dark } from '@/theme/appearance';

interface ActivityDay {
  date: string;
  count: number;
}

interface ActivityCell extends ActivityDay {
  level: number;
}

const days = ref<ActivityDay[]>([]);
const total = ref(0);
const loading = ref(true);

const parseDate = (s: string) => {
  const [y, m, d] = s.split('-').map(Number);
  return new Date(y, (m || 1) - 1, d || 1);
};

const maxCount = computed(() => days.value.reduce((max, d) => Math.max(max, d.count), 0));

const levelOf = (count: number) => {
  if (!count || count <= 0) return 0;
  const max = maxCount.value || 1;
  return Math.min(4, Math.max(1, Math.ceil((count / max) * 4)));
};

// 以周一为一周的第一天，前置空位把第一天对齐到对应星期
const paddedCells = computed<(ActivityDay | null)[]>(() => {
  if (!days.value.length) return [];
  const first = parseDate(days.value[0].date);
  const offset = (first.getDay() + 6) % 7;
  const list: (ActivityDay | null)[] = [];
  for (let i = 0; i < offset; i++) list.push(null);
  for (const d of days.value) list.push(d);
  while (list.length % 7 !== 0) list.push(null);
  return list;
});

const weekCount = computed(() => Math.ceil(paddedCells.value.length / 7));

// 按列（周）优先排列，便于 CSS grid 纵向铺满 7 行
const cells = computed(() => {
  const padded = paddedCells.value;
  const weeks = weekCount.value;
  const ordered: (ActivityCell | null)[] = [];
  for (let w = 0; w < weeks; w++) {
    for (let d = 0; d < 7; d++) {
      const item = padded[w * 7 + d] ?? null;
      ordered.push(item ? { ...item, level: levelOf(item.count) } : null);
    }
  }
  return ordered;
});

const monthLabels = computed(() => {
  const padded = paddedCells.value;
  const weeks = weekCount.value;
  const labels: string[] = new Array(weeks).fill('');
  let lastMonth = -1;
  for (let w = 0; w < weeks; w++) {
    const firstDay = padded.slice(w * 7, w * 7 + 7).find(Boolean) as ActivityDay | undefined;
    if (!firstDay) continue;
    const date = parseDate(firstDay.date);
    const month = date.getMonth();
    if (month !== lastMonth && date.getDate() <= 7) {
      labels[w] = `${month + 1}月`;
      lastMonth = month;
    }
  }
  return labels;
});

const rangeText = computed(() => {
  if (!days.value.length) return '';
  const start = days.value[0].date.replace(/-/g, '/').slice(2);
  const end = days.value[days.value.length - 1].date.replace(/-/g, '/').slice(2);
  return `${start} - ${end}`;
});

onMounted(async () => {
  try {
    const res = await useApiStore().VideoSyncActivity(365);
    if (res.code === 0 && res.data) {
      days.value = (res.data.days || []).map((d: ActivityDay) => ({ date: d.date, count: Number(d.count) || 0 }));
      total.value = Number(res.data.total) || days.value.reduce((sum, d) => sum + d.count, 0);
    }
  } catch (e) {
    console.warn('获取一年活跃度失败：', e);
  } finally {
    loading.value = false;
  }
});
</script>

<style scoped lang="less">
.activity-heatmap {
  margin: 24px 0 0;
  padding: 22px 24px 18px;
  border: 1px solid rgba(148, 163, 184, 0.18);
  border-radius: 18px;
  background: rgba(255, 255, 255, 0.72);
  box-shadow: 0 10px 30px rgba(15, 23, 42, 0.05);
  --heat-empty: #ebedf0;
  --heat-level-1: #9be9a8;
  --heat-level-2: #40c463;
  --heat-level-3: #30a14e;
  --heat-level-4: #216e39;
}

.activity-heatmap.aurora:not(.dark) {
  border-color: rgba(148, 163, 184, 0.2);
  background: rgba(255, 255, 255, 0.88);
  box-shadow: 0 10px 30px rgba(15, 23, 42, 0.06);
}

.activity-heatmap.dark {
  border-color: rgba(148, 163, 184, 0.16);
  background: rgba(15, 23, 42, 0.72);
  box-shadow: 0 18px 40px rgba(0, 0, 0, 0.18);
  --heat-empty: rgba(148, 163, 184, 0.16);
  --heat-level-1: #0e4429;
  --heat-level-2: #006d32;
  --heat-level-3: #26a641;
  --heat-level-4: #39d353;
}

.heatmap-header {
  display: flex;
  flex-wrap: wrap;
  gap: 8px 16px;
  align-items: flex-end;
  justify-content: space-between;
  margin-bottom: 16px;
}

.heatmap-heading .section-title {
  margin: 0;
  font-size: 17px;
  font-weight: 650;
}

.heatmap-subtitle {
  margin: 4px 0 0;
  color: #64748b;
  font-size: 12px;
  line-height: 1.4;
}

.activity-heatmap.dark .heatmap-subtitle,
.activity-heatmap.dark .heatmap-subtitle {
  color: rgba(148, 163, 184, 0.86);
}

.heatmap-range {
  color: #64748b;
  font-size: 12px;
  font-variant-numeric: tabular-nums;
  white-space: nowrap;
}

.activity-heatmap.dark .heatmap-range,
.activity-heatmap.dark .heatmap-range {
  color: rgba(148, 163, 184, 0.86);
}

.heatmap-loading,
.heatmap-empty {
  display: flex;
  align-items: center;
  justify-content: center;
  min-height: 120px;
  color: #94a3b8;
  font-size: 13px;
}

.heatmap-body {
  width: 100%;
}

.heatmap-scroll {
  overflow-x: auto;
  padding-bottom: 2px;
}

.heatmap-inner {
  min-width: 640px;
}

.heatmap-months {
  display: grid;
  gap: 3px;
  margin-bottom: 5px;
}

.heatmap-month {
  overflow: visible;
  color: #64748b;
  font-size: 11px;
  line-height: 1.2;
  white-space: nowrap;
}

.activity-heatmap.dark .heatmap-month,
.activity-heatmap.dark .heatmap-month {
  color: rgba(148, 163, 184, 0.86);
}

.heatmap-grid {
  display: grid;
  grid-template-rows: repeat(7, auto);
  grid-auto-flow: column;
  gap: 3px;
}

.heatmap-cell {
  display: block;
  width: 100%;
  aspect-ratio: 1 / 1;
  border-radius: 3px;
  background: #ebedf0;
  transition: transform 0.12s ease, box-shadow 0.12s ease;
}

.heatmap-cell:not(.blank):hover {
  transform: scale(1.18);
  box-shadow: 0 0 0 1px rgba(15, 23, 42, 0.25);
  position: relative;
  z-index: 1;
}

.heatmap-cell.blank {
  background: transparent;
}

.heatmap-cell.level-0 {
  background: var(--heat-empty);
}

.heatmap-cell.level-1 {
  background: var(--heat-level-1);
}

.heatmap-cell.level-2 {
  background: var(--heat-level-2);
}

.heatmap-cell.level-3 {
  background: var(--heat-level-3);
}

.heatmap-cell.level-4 {
  background: var(--heat-level-4);
}

.heatmap-footer {
  display: flex;
  flex-wrap: wrap;
  gap: 8px 16px;
  align-items: center;
  justify-content: space-between;
  margin-top: 12px;
}

.heatmap-hint {
  color: #94a3b8;
  font-size: 12px;
}

.heatmap-legend {
  display: flex;
  gap: 4px;
  align-items: center;
  color: #64748b;
  font-size: 11px;
}

.activity-heatmap.dark .heatmap-legend,
.activity-heatmap.dark .heatmap-legend {
  color: rgba(148, 163, 184, 0.86);
}

.heatmap-legend .heatmap-cell {
  width: 12px;
  height: 12px;
  aspect-ratio: auto;
  flex: 0 0 auto;
}

.heatmap-legend .heatmap-cell:hover {
  transform: none;
  box-shadow: none;
}

@media (max-width: 767.98px) {
  .activity-heatmap {
    padding: 16px 14px 14px;
    border-radius: 14px;
  }
}
</style>
