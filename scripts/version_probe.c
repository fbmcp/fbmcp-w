/* Copyright (c) 2026 Ioannis Brant-Ioannidis
 * SPDX-License-Identifier: MIT
 *
 * Prints the versions the native libraries report, as JSON. The file is
 * embedded into Fbmcp.Native, which refuses to run against libraries that
 * report other versions (docs/features/native-interop.md). */
#include <stdio.h>

#include "fbmdr.h"
#include "fbme/fbme_c.h"
#include "fbmp/fbmp_c.h"

int main(void) {
  printf("{\"fbme\": \"%s\", \"fbmp\": \"%s\", \"fbmdr\": \"%s\"}\n",
         fbme_version(), fbmp_version(), fbmdr_version());
  return 0;
}
