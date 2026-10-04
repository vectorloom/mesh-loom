// "My orders": GET /api/orders (the signed-in customer's own, newest first).
(function () {
  'use strict';
  const api = window.storeApi;

  Vue.createApp({
    data() {
      return { orders: [], page: 1, totalPages: 0, loading: true, error: '' };
    },
    mounted() {
      return this.load(1);
    },
    methods: {
      money: api.money,
      async load(page) {
        this.loading = true;
        this.error = '';
        try {
          const result = await api.get('/api/orders?page=' + page);
          this.orders = result.items;
          this.page = result.page;
          this.totalPages = result.totalPages;
        } catch (e) {
          this.error = e.title;
        } finally {
          this.loading = false;
        }
      },
    },
  }).mount('#my-orders');
})();
