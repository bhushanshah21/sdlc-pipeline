---
id: FEAT-001
type: feature
priority: high
status: pending
title: Add region filter and monthly totals to the Sales page
requested_by: Sales Operations
---

# Add region filter and monthly totals to the Sales page

Sales managers need to see orders for a single region and the total for each month.

## Details

- Add a **Region** drop-down to `SampleApp/Components/Pages/Sales.razor` (All, North, South, East, West).
- Show a monthly totals table under the orders grid (month, order count, total amount).
- Totals must come from the existing `sales.usp_MonthlySalesReport` stored procedure, extended with an optional `@Region` parameter.
- The SSRS report `Reports/SSRS/MonthlySales.rdl` should accept the same optional Region parameter.

## Acceptance criteria

1. Choosing a region filters the grid and the totals.
2. "All" shows every region.
3. The page stays usable on a phone (single column below the `sm` breakpoint) and meets WCAG 2.1 AA.
4. No destructive DDL; the stored procedure change is idempotent.
