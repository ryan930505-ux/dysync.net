<template>
  <div class="not-found">
    <div>404 Not Found</div>
    <div>path: {{ $route.path }}</div>
  </div>
</template>

<style scoped>
.not-found {
  display: grid;
  place-content: center;
  gap: 8px;
  min-height: 60vh;
  text-align: center;
}
</style>
