import { test } from '@playwright/test';
import { runScheduleIsolation } from '../harness/schedule-isolation.mjs';

test('legacy schedules stay isolated between users across a server restart', async () => {
    test.setTimeout(1_500_000);
    await runScheduleIsolation();
});
