// The order status page: polls GET /api/orders/{id} every 2 s, every 10 s once the page has been
// open for a minute, and stops at a terminal status (Completed, Failed, Compensated). The server
// supplies the text for every status, the customer-safe reason and the tracking number.
(function () {
  'use strict';
  const api = window.storeApi;
  const root = document.getElementById('order-status');

  const FAST_INTERVAL_MS = 2000;
  const SLOW_INTERVAL_MS = 10000;
  const BACK_OFF_AFTER_MS = 60000;

  Vue.createApp({
    data() {
      return {
        orderId: root.dataset.orderId,
        productNames: JSON.parse(root.dataset.productNames || '{}'),
        steps: ['Placed', 'Reserved', 'Paid', 'Shipped', 'Completed'],
        order: null,
        error: '',
        startedAt: Date.now(),
        timer: null,
      };
    },
    mounted() {
      this.poll();
    },
    unmounted() {
      clearTimeout(this.timer);
    },
    methods: {
      money: api.money,
      async poll() {
        try {
          this.order = await api.get('/api/orders/' + this.orderId);
          this.error = '';
        } catch (e) {
          if (e.status === 404) {
            this.error = e.title;
            return; // nothing to wait for
          }
          // Transient: keep the last known status and try again.
          this.error = e.title + ' We\'ll keep checking.';
        }

        if (this.order && this.order.isTerminal) {
          return;
        }

        const elapsed = Date.now() - this.startedAt;
        this.timer = setTimeout(() => this.poll(), elapsed < BACK_OFF_AFTER_MS ? FAST_INTERVAL_MS : SLOW_INTERVAL_MS);
      },
    },
  }).mount('#order-status');
})();
