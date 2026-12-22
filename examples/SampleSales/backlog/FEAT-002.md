---
id: FEAT-002
type: feature
priority: medium
status: pending
title: Add a customer details page
ui: true
requested_by: Sales Operations
---

# Add a customer details page

Sales managers want to open a customer from the Sales page and see who they are and what they have ordered.

`ui: true` in the frontmatter marks this item as UI work: after the plan is approved, the factory's designer makes
HTML mockups from `design/tokens.json`, and a person approves them before any code is written.

## Details

- New page `/customers/{id}` with the customer's name, region and contact email.
- A table of the customer's orders (order, date, total), newest first, with the lifetime total underneath.
- The customer name on the Sales page links to the new page.

## Acceptance criteria

1. The page shows the customer and every order, newest first.
2. An unknown customer id shows a friendly "customer not found" message, not an error page.
3. The page stays usable on a phone (single column) and meets WCAG 2.1 AA.
4. Colors, fonts and spacing come from the project's design tokens only.
