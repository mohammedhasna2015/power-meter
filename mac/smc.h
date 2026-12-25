#ifndef SMC_H
#define SMC_H
// Reads a numeric value from the System Management Controller. Returns 0 on success.
int smc_read(const char *key, double *value);
#endif
