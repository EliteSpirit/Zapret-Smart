// Linux, no root or network needed. Run with make -C engine/nfq test-lists.
#include <assert.h>
#include <unistd.h>
#include "hostlist.h"
#include "ipset.h"

struct params_s params;

static void replace(const char *path, const char *data)
{
	FILE *file = fopen(path, "wb");
	assert(file);
	assert(fputs(data, file) >= 0);
	assert(!fclose(file));
}

int main(int argc, char **argv)
{
	char path[] = "./zs-list-XXXXXX";
	int fd = mkstemp(path);
	assert(fd >= 0);
	close(fd);
	struct hostlist_file *hosts = hostlist_files_add(&params.hostlists, path);
	struct ipset_file *ips = ipset_files_add(&params.ipsets, path);
	struct in_addr original;
	assert(hosts && ips && inet_pton(AF_INET, "192.0.2.1", &original) == 1);

	replace(path, "192.0.2.1\n");
	assert(LoadAllHostLists() && LoadAllIpsets());
	replace(path, "\x1f\x8b");
	assert(LoadAllHostLists() && LoadAllIpsets());
	assert(HostlistPoolGetStr(hosts->hostlist, "192.0.2.1"));
	assert(ipset4Check(ips->ipset.ips4, &original, 32));

	replace(path, "2001:db8::1\n");
	assert(LoadAllHostLists() && LoadAllIpsets());
	assert(!HostlistPoolGetStr(hosts->hostlist, "192.0.2.1"));
	assert(HostlistPoolGetStr(hosts->hostlist, "2001:db8::1"));
	assert(!ips->ipset.ips4 && ips->ipset.ips6);
	replace(path, "");
	assert(LoadAllHostLists() && LoadAllIpsets());
	assert(!hosts->hostlist && IPSET_EMPTY(&ips->ipset));
	hostlist_files_destroy(&params.hostlists);
	ipset_files_destroy(&params.ipsets);
	unlink(path);
	return 0;
}
